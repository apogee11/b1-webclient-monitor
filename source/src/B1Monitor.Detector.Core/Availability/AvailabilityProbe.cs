using System.Text.Json;
using System.Text.Json.Serialization;
using B1Monitor.Contracts;

namespace B1Monitor.Detector.Core.Availability;

/// <summary>Tabla de puertos TCP en escucha del propio equipo (IPv4).</summary>
public interface IListenTable
{
    /// <summary>Puertos en escucha, o <c>null</c> si no se pudo leer la tabla (entonces no se decide nada ese ciclo).</summary>
    HashSet<int>? PuertosEnEscucha();
}

/// <summary>Conexión TCP corta (sin enviar nada) a un destino remoto.</summary>
public interface IRemoteConnector
{
    bool Conectar(string host, int puerto, TimeSpan espera);
}

public sealed class RemoteTarget
{
    [JsonPropertyName("service")]
    public string Service { get; set; } = "";

    [JsonPropertyName("host")]
    public string Host { get; set; } = "";

    [JsonPropertyName("port")]
    public int Port { get; set; }

    [JsonPropertyName("label")]
    public string? Label { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

/// <summary>Sección <c>availability</c> del <c>config.json</c>.</summary>
public sealed class AvailabilityOptions
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    [JsonPropertyName("interval_seconds")]
    public double IntervalSeconds { get; set; } = 5.0;

    [JsonPropertyName("confirm_failures")]
    public int ConfirmFailures { get; set; } = 2;

    [JsonPropertyName("connect_timeout_seconds")]
    public double ConnectTimeoutSeconds { get; set; } = 1.5;

    [JsonPropertyName("remote_targets")]
    public List<RemoteTarget> RemoteTargets { get; set; } = new();

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

/// <summary>
/// Disponibilidad de servicios: ¿acepta conexiones el puerto? Servicios LOCALES: tabla de puertos en escucha (cero
/// tráfico). Destinos REMOTOS: un <c>connect()</c> TCP corto sin enviar datos. «Caído» = <c>ConfirmFailures</c> sondeos
/// fallidos seguidos, con <c>since</c> = el primer fallo. No necesita Administrador.
/// </summary>
public sealed class AvailabilityProbe : IAvailSource, IDisposable
{
    private sealed class Estado
    {
        public required string K { get; init; }

        public required string Svc { get; init; }

        public required int Port { get; init; }

        public string? Host { get; init; }

        public required string Label { get; init; }

        public bool? Up { get; set; }

        public double Since { get; set; }

        public int Fails { get; set; }

        public double FirstFail { get; set; }
    }

    private readonly object _cerrojo = new();
    private readonly List<Estado> _objetivos;
    private readonly Dictionary<string, Estado> _estado = new();
    private readonly IListenTable _tabla;
    private readonly IRemoteConnector _conector;
    private readonly Func<double> _reloj;
    private readonly int _confirmar;
    private readonly TimeSpan _espera;
    private readonly double _intervalo;
    private double? _t;
    private CancellationTokenSource? _parada;
    private Task? _tarea;

    public bool Habilitada { get; }

    public int NumObjetivos => _objetivos.Count;

    public AvailabilityProbe(AvailabilityOptions opciones, IReadOnlyDictionary<string, ServicioCatalogo> servicios,
        IListenTable tabla, IRemoteConnector conector, Func<double>? reloj = null)
    {
        Habilitada = opciones.Enabled;
        _intervalo = Math.Max(1.0, opciones.IntervalSeconds);
        _confirmar = Math.Max(1, opciones.ConfirmFailures);
        _espera = TimeSpan.FromSeconds(Math.Max(0.2, opciones.ConnectTimeoutSeconds));
        _tabla = tabla;
        _conector = conector;
        _reloj = reloj ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0);
        _objetivos = Construir(servicios, opciones.RemoteTargets);
    }

    private static List<Estado> Construir(IReadOnlyDictionary<string, ServicioCatalogo> servicios, List<RemoteTarget> remotos)
    {
        var salida = new List<Estado>();
        foreach (var (svc, sc) in servicios)
        {
            if (sc.Probe == false)
            {
                continue;
            }
            foreach (var p in sc.Ports)
            {
                var label = sc.Ports.Count == 1 ? svc : $"{svc} :{p}";
                salida.Add(new Estado { K = $"{svc}:{p}", Svc = svc, Port = p, Host = null, Label = label });
            }
        }
        foreach (var r in remotos)
        {
            if (string.IsNullOrEmpty(r.Service) || string.IsNullOrEmpty(r.Host) || r.Port is < 1 or > 65535)
            {
                continue;
            }
            salida.Add(new Estado
            {
                K = $"{r.Service}:{r.Port}@{r.Host}", Svc = r.Service, Port = r.Port, Host = r.Host,
                Label = string.IsNullOrEmpty(r.Label) ? $"{r.Service} ({r.Host})" : r.Label,
            });
        }
        return salida;
    }

    /// <summary>Un ciclo de sondeo (público para las pruebas; el hilo lo llama cada <c>interval_seconds</c>).</summary>
    public void SondearUnaVez()
    {
        var escucha = _tabla.PuertosEnEscucha();
        var ahora = _reloj();
        var resultados = new Dictionary<string, bool>();
        foreach (var tg in _objetivos)
        {
            if (tg.Host is null)
            {
                if (escucha is null)
                {
                    continue;
                }
                resultados[tg.K] = escucha.Contains(tg.Port);
            }
            else
            {
                resultados[tg.K] = _conector.Conectar(tg.Host, tg.Port, _espera);
            }
        }
        lock (_cerrojo)
        {
            _t = ahora;
            foreach (var tg in _objetivos)
            {
                if (!resultados.TryGetValue(tg.K, out var ok))
                {
                    continue;
                }
                if (!_estado.TryGetValue(tg.K, out var st))
                {
                    st = _estado[tg.K] = new Estado { K = tg.K, Svc = tg.Svc, Port = tg.Port, Host = tg.Host, Label = tg.Label, Since = ahora };
                }
                if (ok)
                {
                    if (st.Up != true)
                    {
                        st.Up = true;
                        st.Since = ahora;
                    }
                    st.Fails = 0;
                }
                else
                {
                    st.Fails++;
                    if (st.Fails == 1)
                    {
                        st.FirstFail = ahora;
                    }
                    if (st.Up != false && st.Fails >= _confirmar)
                    {
                        st.Up = false;
                        st.Since = st.FirstFail;
                    }
                }
            }
        }
    }

    public AvailSnapshot? Snapshot()
    {
        lock (_cerrojo)
        {
            if (_t is null)
            {
                return null;
            }
            return new AvailSnapshot
            {
                T = _t.Value,
                Interval = _intervalo,
                Targets = _estado.Values.Where(s => s.Up is not null).Select(s => new AvailTarget
                {
                    K = s.K, Svc = s.Svc, Port = s.Port, Host = s.Host, Label = s.Label, Up = s.Up!.Value, Since = s.Since,
                }).ToList(),
            };
        }
    }

    public void Iniciar()
    {
        if (!Habilitada || _objetivos.Count == 0 || _tarea is not null)
        {
            return;
        }
        _parada = new CancellationTokenSource();
        var ct = _parada.Token;
        _tarea = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    SondearUnaVez();
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    // un ciclo fallido no detiene la sonda (igual que el try/except del Python)
                }
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(_intervalo), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }, ct);
    }

    public void Detener()
    {
        _parada?.Cancel();
        try
        {
            _tarea?.Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
            // cancelación esperada
        }
    }

    public void Dispose()
    {
        Detener();
        _parada?.Dispose();
    }
}
