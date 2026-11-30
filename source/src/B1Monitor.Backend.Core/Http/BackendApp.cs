using System.Net;
using System.Text.Json;
using B1Monitor.Backend.Core.Endpoints;
using B1Monitor.Backend.Core.Enrollment;
using B1Monitor.Backend.Core.Store;
using B1Monitor.Backend.Core.Tls;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace B1Monitor.Backend.Core.Http;

/// <summary>
/// El backend completo: almacén, ajustes, registro de detectores, agregador, hilo de purga y servidor Kestrel con el
/// router de la API. Se arranca con <see cref="Iniciar"/> y se para con <see cref="Dispose"/>.
/// </summary>
public sealed partial class BackendApp : IAsyncDisposable, IDisposable
{
    public const long IngestMaxBytes = 8 * 1024 * 1024;

    private readonly Dictionary<string, Dictionary<string, object?>> _serviciosDetectores = new(StringComparer.Ordinal);
    private readonly object _lockServicios = new();
    private WebApplication? _app;
    private int _sseActivos;

    public BackendApp(BackendOptions opciones)
    {
        Opciones = opciones;
        Reloj = opciones.Reloj ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0);
        Log = opciones.Log ?? (_ => { });
        Inicio = Reloj();
        if (!opciones.EscuchaEnLoopback)
        {
            Log($"WARNING: listening on {opciones.ListenHost}. Any machine that can reach the port can change settings and delete the " +
                "history (header X-Monitor: 1); the UI has no authentication. Restrict access with the firewall.");
        }
        Settings = new Settings(opciones.SettingsPath);
        if (Settings.Migrado is not null)
        {
            Log($"Ajustes migrados: {Settings.Migrado}");
        }
        Store = new EventStore(opciones.StorePath, Settings.RetentionSeconds, (int)Math.Min(Settings.MaxDbMb, int.MaxValue), opciones.MaxScanRows, Reloj);
        Store.SetPushInterval(Settings.PushIntervalSeconds);
        if (Store.Migrado is { } m)
        {
            Log($"Schema MIGRATION: {m.Origen} ({m.Filas} rows, backup {m.Copia})");
        }
        Agregador = new Aggregator(new AggregatorOptions
        {
            RingEvents = opciones.RingEvents,
            RingBytesBudget = opciones.RingBytesBudget,
            FullFlushInterval = opciones.FullFlushInterval,
            UiSnapshotEvents = opciones.UiSnapshotEvents,
            ResourceSnapshot = opciones.ResourceSnapshot,
            ResourceHistory = opciones.ResourceHistory,
            PersistIntervalSeconds = opciones.PersistIntervalSeconds,
            SaveDir = opciones.SaveDir,
        }, Store, Reloj, Log);
        Limitador = new LimitadorIntentos(Reloj);
        Altas = new EnrollmentStore(opciones.StorePath, Reloj);
        Registro = new DetectorRegistry(opciones.TopologyPath, Altas.Registrados, Log);
        Alertas = new Avisos.AvisosStore(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(opciones.SettingsPath))!, "avisos.json"));
        Correo = opciones.Correo ?? new Avisos.EnviadorSmtp();
        Avisador = new Avisos.Avisador(Alertas, Correo, Store.AvisoMarcar, id => Store.AvisoHecho(id, "down"),
            d => Settings.DetectorAliases.GetValueOrDefault(d) ?? d, Log, null, Store.UsoAvisado, Store.UsoMarcar, () => Settings.CentralServerName);
        Agregador.AlMuestraRecursos = (d, t, c, m) => _ = Avisador.AlMuestra(d, t, c, m);
        Store.AlCambioDisponibilidad = Avisador.Encolar;
        Purga = new PurgadorHilo(Store, Settings, Log);
        Purga.Solicitar("auto");
    }

    public BackendOptions Opciones { get; }

    public Func<double> Reloj { get; }

    public Action<string> Log { get; }

    public double Inicio { get; }

    public Settings Settings { get; }

    public Avisos.AvisosStore Alertas { get; }

    public Avisos.IEnviadorCorreo Correo { get; }

    internal Avisos.Avisador Avisador { get; }

    public EventStore Store { get; }

    public Aggregator Agregador { get; }

    public DetectorRegistry Registro { get; }

    public EnrollmentStore Altas { get; }

    internal LimitadorIntentos Limitador { get; }

    public PurgadorHilo Purga { get; }

    /// <summary>Puerto real en el que escucha (útil con puerto 0).</summary>
    public int Puerto { get; private set; }

    /// <summary>Huella SHA-256 del certificado servido (null si es HTTP plano).</summary>
    public string? Huella { get; private set; }

    public async Task Iniciar()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            k.Limits.MaxRequestBodySize = IngestMaxBytes + 1024;
            k.Limits.KeepAliveTimeout = TimeSpan.FromMinutes(2);
            var host = Opciones.ListenHost;
            if (Opciones.Certificado is { } cert)
            {
                k.ConfigurarHttps(host, Opciones.ListenPort, cert);
            }
            else
            {
                var ip = host is "localhost" ? IPAddress.Loopback : host is "*" or "+" or "0.0.0.0" ? IPAddress.Any : IPAddress.Parse(host);
                k.Listen(ip, Opciones.ListenPort, o => o.Protocols = HttpProtocols.Http1);
            }
        });
        if (Opciones.Certificado is { } c)
        {
            Huella = CertService.Huella(c);
            builder.Services.AddSingleton<IHuellaServidor>(new HuellaServidor(Huella, c.NotAfter));
        }
        var app = builder.Build();
        app.Run(Despachar);
        await app.StartAsync();
        var direccion = app.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>()
            .Features.Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()!.Addresses.First();
        Puerto = new Uri(direccion.Replace("[::]", "localhost", StringComparison.Ordinal).Replace("0.0.0.0", "localhost", StringComparison.Ordinal)).Port;
        _app = app;
    }

    /// <summary>Quién ha empujado datos y cuándo (modelo push: no hay sondeo).</summary>
    internal List<Dictionary<string, object?>> SaludDetectores()
    {
        var res = new List<Dictionary<string, object?>>();
        foreach (var nombre in Registro.Nombres())
        {
            var stat = Agregador.IngestStatDe(nombre);
            var visto = stat?.LastSeen;
            res.Add(new Dictionary<string, object?>
            {
                ["name"] = nombre,
                ["up"] = visto is { } v && Reloj() - v < Store.SilencioMaximoS,
                ["last_seen"] = visto,
                ["events_total"] = stat?.Events ?? 0L,
                ["origin"] = Registro.Origen(nombre),
                ["version"] = VersionDe(nombre),
            });
        }
        return res;
    }

    internal void GuardarServicios(string detector, JsonElement servicios)
    {
        if (ValorJson(servicios) is Dictionary<string, object?> d)
        {
            lock (_lockServicios)
            {
                _serviciosDetectores[detector] = d;
            }
        }
    }

    internal Dictionary<string, object?> ServiciosUnidos()
    {
        var res = new Dictionary<string, object?>();
        lock (_lockServicios)
        {
            foreach (var svc in _serviciosDetectores.Values)
            {
                foreach (var kv in svc)
                {
                    res[kv.Key] = kv.Value;
                }
            }
        }
        return res;
    }

    private static object? ValorJson(JsonElement e) => Contracts.ValorJson.Convertir(e);

    internal bool TrySseSlot()
    {
        if (Interlocked.Increment(ref _sseActivos) > Opciones.MaxSseClients)
        {
            Interlocked.Decrement(ref _sseActivos);
            return false;
        }
        return true;
    }

    internal void ReleaseSseSlot() => Interlocked.Decrement(ref _sseActivos);

    public int SseActivos => Volatile.Read(ref _sseActivos);

    private int _liberada;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _liberada, 1) == 1)
        {
            return;
        }
        if (_app is not null)
        {
            await _app.StopAsync(TimeSpan.FromSeconds(3));
            await _app.DisposeAsync();
            _app = null;
        }
        Avisador.Dispose();
        Purga.Dispose();
        Agregador.Dispose();
        Altas.Dispose();
        Store.Dispose();
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
}
