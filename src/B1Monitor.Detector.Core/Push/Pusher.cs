using System.Net.Http.Headers;
using B1Monitor.Common.Tls;
using B1Monitor.Contracts;
using B1Monitor.Detector.Core.Availability;
using B1Monitor.Detector.Core.Store;

namespace B1Monitor.Detector.Core.Push;

/// <summary>
/// Empuja los eventos de este detector al backend (conexión SIEMPRE saliente). Fuente: la cola durable
/// (<see cref="EventStore.PendingSince"/>), así un reinicio o una caída del backend no pierde nada que no se haya purgado
/// por volumen. <c>last_pushed_id</c> solo avanza con un 2xx del lote COMPLETO; si falla, se reintenta el mismo lote con
/// backoff exponencial con jitter. Siempre se envía algo (aunque sean 0 eventos): es el latido de vida.
/// Contrato congelado: CONTRATOS §1 (Content-Length, nunca chunked; <c>X-Monitor-Contract</c> y <c>X-Detector-Version</c>).
/// </summary>
public sealed class Pusher : IDisposable
{
    public const double OpenMaxAgeS = 600.0;
    public const int OpenMaxTracked = 2000;
    public const double BackoffInitS = 1.0;
    public const double BackoffMaxS = 60.0;
    public const int ResBatch = 200;

    private readonly string _nombre;
    private readonly EventStore _almacen;
    private readonly LocalStore? _local;
    private readonly IAvailSource? _avail;
    private readonly string _token;
    private readonly IReadOnlyDictionary<string, ServicioCatalogo> _servicios;
    private readonly PushOptions _opc;
    private readonly string _version;
    private readonly Action<string> _registro;
    private readonly Func<double> _reloj;
    private readonly Random _azar = new();
    private readonly HttpClient _http;
    private readonly string _url;
    private readonly OrderedDictionary<long, (double Primera, int Rev)> _abiertos = new();
    private CancellationTokenSource? _parada;
    private Task? _tarea;
    private long _resCursor;
    private long _ultimoAvisoPurga;
    private int _fallosSeguidos;
    private double? _intervaloRemoto;
    private bool _hayMas;
    private double? _ultimoExito;
    private string? _ultimoError;

    public Pusher(string nombreDetector, EventStore almacen, string token,
        IReadOnlyDictionary<string, ServicioCatalogo> servicios, PushOptions opciones, string versionDetector,
        LocalStore? local = null, IAvailSource? avail = null, Action<string>? registro = null, Func<double>? reloj = null,
        HttpMessageHandler? manejador = null)
    {
        _nombre = nombreDetector;
        _almacen = almacen;
        _token = token;
        _servicios = servicios;
        _opc = opciones;
        _version = versionDetector;
        _local = local;
        _avail = avail;
        _registro = registro ?? (_ => { });
        _reloj = reloj ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0);
        _url = (opciones.BackendUrl ?? "").Trim();

        if (_url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !opciones.AllowInsecureHttp)
        {
            throw new InvalidOperationException(
                "push.backend_url is http:// and allow_insecure_http is not enabled: nothing is sent unencrypted " +
                "(only allowed by writing it by hand in config.json, for test networks).");
        }
        if (_url.Length > 0 && !_url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                            && !_url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("push.backend_url must start with https:// (or http:// with allow_insecure_http).");
        }

        if (manejador is null)
        {
            var sockets = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,           // ADR 0007: el Bearer nunca viaja a un host no verificado
                UseProxy = false,
                ConnectTimeout = TimeSpan.FromSeconds(Math.Max(1.0, opciones.TimeoutSeconds)),
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            };
            if (_url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                sockets.SslOptions.RemoteCertificateValidationCallback =
                    ValidacionTls.CrearCallback(opciones.PinnedSha256, opciones.CaCert);
            }
            manejador = sockets;
        }
        _http = new HttpClient(manejador, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public bool Habilitado => _url.Length > 0;

    /// <summary>Segundos entre envíos: el que dicta el backend en su última respuesta, o el de <c>config.json</c>.</summary>
    public double IntervaloActual => _intervaloRemoto ?? _opc.IntervalSeconds;

    // ------------------------------------------------------------------ ciclo de vida
    public void Iniciar()
    {
        if (_tarea is not null)
        {
            return;
        }
        _parada = new CancellationTokenSource();
        _tarea = Task.Run(() => EjecutarAsync(_parada.Token));
    }

    public void Detener()
    {
        _parada?.Cancel();
        try
        {
            _tarea?.Wait(TimeSpan.FromSeconds(10));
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
        _http.Dispose();
    }

    private async Task EjecutarAsync(CancellationToken ct)
    {
        if (!Habilitado)
        {
            _registro("pusher: push.backend_url is empty in config.json; this detector pushes nothing " +
                      "(it still serves its read-only local API for debugging).");
            return;
        }
        try
        {
            var ahora = _reloj();
            foreach (var id in _almacen.RecentPendingHttp(ahora - OpenMaxAgeS, _almacen.GetLastPushedId()))
            {
                _abiertos[id] = (ahora, 0);
            }
        }
        catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            // retomar la vigilancia es una ayuda: no impide empujar
        }

        while (!ct.IsCancellationRequested)
        {
            bool ok;
            try
            {
                ok = await EmpujarUnaVezAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                _ultimoError = $"{e.GetType().Name}: {e.Message}";
                _registro("pusher: unexpected failure, will retry with backoff: " + _ultimoError);
                ok = false;
            }
            double espera;
            if (ok)
            {
                _fallosSeguidos = 0;
                // Si el lote salió lleno hay más cola: seguir sin esperar, o con intervalos largos nunca se vaciaría.
                espera = _hayMas ? 0.2 : Math.Max(0.2, IntervaloActual);
            }
            else
            {
                _fallosSeguidos++;
                espera = Backoff(_fallosSeguidos, _azar.NextDouble());
            }
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(espera), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary><c>min(60, 1 * 2^min(fallos, 6)) + jitter</c>, con jitter en [0, 1).</summary>
    public static double Backoff(int fallosSeguidos, double jitter) =>
        Math.Min(BackoffMaxS, BackoffInitS * Math.Pow(2, Math.Min(fallosSeguidos, 6))) + jitter;

    // ------------------------------------------------------------------ un envío
    private sealed record Recogida(
        List<Evento> Lote, List<Evento> Pendientes, long ResCursorNuevo, List<long> Vigilar, List<long> Olvidar,
        List<MuestraRecursos> Muestras);

    private Recogida Recoger()
    {
        var ultimo = _almacen.GetLastPushedId();
        var pendientes = _almacen.PendingSince(ultimo, _opc.BatchMaxEvents < 1 ? 1 : _opc.BatchMaxEvents);
        var ahora = _reloj();
        var lote = new List<Evento>();
        var olvidar = new List<long>();

        // 1) http que se empujaron en curso y ya cambiaron (o caducaron)
        var reenviar = new List<Evento>();
        if (_abiertos.Count > 0)
        {
            Dictionary<long, Evento> actuales;
            try
            {
                actuales = _almacen.GetMany(_abiertos.Keys.ToList());
            }
            catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
            {
                actuales = new Dictionary<long, Evento>();
            }
            foreach (var (id, (primera, _)) in _abiertos.ToList())
            {
                if (!actuales.TryGetValue(id, out var ev) || ahora - primera > OpenMaxAgeS)
                {
                    olvidar.Add(id);
                }
                else if (ev.State != "pending")
                {
                    reenviar.Add(ev);
                    olvidar.Add(id);
                }
            }
        }

        foreach (var ev in reenviar.Concat(pendientes))
        {
            var item = SessionRelevante(ev) ? new Evento(ev) : ev.Lean();
            item["detector"] = _nombre;
            item["local_id"] = ev.TryGetValue("id", out var id) ? id : null;
            lote.Add(item);
        }
        var vigilar = pendientes.Where(e => e is { Kind: "http", State: "pending" }).Select(e => e.Entero("id") ?? 0).ToList();

        var muestras = new List<MuestraRecursos>();
        var cursorRes = _resCursor;
        if (_local is not null)
        {
            var (c, items) = _local.ResourcesSince(_resCursor, ResBatch);
            cursorRes = c;
            muestras.AddRange(items.OfType<MuestraRecursos>());
        }
        return new Recogida(lote, pendientes, cursorRes, vigilar, olvidar, muestras);
    }

    /// <summary>
    /// Un intento de envío. Siempre manda algo (aunque sean 0 eventos): es también el latido de vida del detector.
    /// -&gt; <c>true</c> si el backend confirmó con 2xx.
    /// </summary>
    public async Task<bool> EmpujarUnaVezAsync(CancellationToken ct = default)
    {
        var r = Recoger();
        var peticion = new IngestRequest
        {
            Events = r.Lote,
            Res = r.Muestras,
            Services = new Dictionary<string, ServicioCatalogo>(_servicios),
            Avail = _avail?.Snapshot(),
        };
        var cuerpo = JsonContrato.Serializar(peticion);
        using var msg = new HttpRequestMessage(HttpMethod.Post, _url) { Content = new ByteArrayContent(cuerpo) };
        msg.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        msg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        msg.Headers.TryAddWithoutValidation("X-Monitor-Contract", ContratoVersion.Actual.ToString(System.Globalization.CultureInfo.InvariantCulture));
        msg.Headers.TryAddWithoutValidation("X-Detector-Version", _version);
        // el tiempo máximo crece con el tamaño del lote (en Python es por operación de socket, no total)
        using var limite = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limite.CancelAfter(TimeSpan.FromSeconds(Math.Max(1.0, _opc.TimeoutSeconds) + cuerpo.Length / 131072.0));
        try
        {
            using var resp = await _http.SendAsync(msg, HttpCompletionOption.ResponseHeadersRead, limite.Token).ConfigureAwait(false);
            var codigo = (int)resp.StatusCode;
            if (codigo is >= 200 and < 300)
            {
                if (r.Pendientes.Count > 0)
                {
                    _almacen.SetLastPushedId(r.Pendientes.Max(e => e.Entero("id") ?? 0));
                }
                _resCursor = r.ResCursorNuevo;
                var ahora = _reloj();
                foreach (var id in r.Olvidar)
                {
                    _abiertos.Remove(id);
                }
                foreach (var id in r.Vigilar)
                {
                    _abiertos[id] = (ahora, 0);
                }
                while (_abiertos.Count > OpenMaxTracked)
                {
                    _abiertos.RemoveAt(0);
                }
                _ultimoExito = _reloj();
                _ultimoError = null;
                _hayMas = r.Pendientes.Count >= _opc.BatchMaxEvents || r.Muestras.Count >= ResBatch;
                await LeerIntervaloAsync(resp, limite.Token).ConfigureAwait(false);
                AvisarSiSePurgo();
                return true;
            }
            _ultimoError = $"backend answered {codigo}";
            AvisarSiSePurgo();
            return false;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            if (ct.IsCancellationRequested)
            {
                throw;
            }
            _ultimoError = $"{e.GetType().Name}: {e.Message}";
            AvisarSiSePurgo();
            return false;
        }
    }

    /// <summary>
    /// El backend dicta la cadencia (ajuste «push_interval_seconds» de su UI) en cada respuesta. Si falta o no es válida se
    /// sigue con el último valor conocido (o el de <c>config.json</c>): un backend antiguo no rompe nada.
    /// </summary>
    private async Task LeerIntervaloAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        try
        {
            var cuerpo = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            var r = JsonContrato.Leer<IngestResponse>(cuerpo);
            if (r?.PushIntervalSeconds is >= 0.5 and <= 3600)
            {
                _intervaloRemoto = r.PushIntervalSeconds;
            }
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or NotSupportedException or InvalidOperationException)
        {
            // respuesta sin cuerpo JSON (backend viejo o de pruebas): se queda el intervalo anterior
        }
    }

    private void AvisarSiSePurgo()
    {
        var purgados = _almacen.GetPurgeStats().PurgedUnackedTotal;
        if (purgados > _ultimoAvisoPurga)
        {
            _registro($"pusher[{_nombre}]: WARNING - {purgados - _ultimoAvisoPurga} events were purged that never got " +
                      "confirmed by the backend (possible data loss from a long outage; raise store_max_events or check " +
                      "connectivity to the backend).");
            _ultimoAvisoPurga = purgados;
        }
    }

    /// <summary>
    /// Eventos que el agregador necesita enteros (Login/Logout de Service Layer, <c>user.svc</c> de tcli, logout de auth):
    /// espejo de <c>Aggregator._session_relevant</c>; el resto viaja como resumen.
    /// </summary>
    public static bool SessionRelevante(Evento d)
    {
        if (d.Kind != "http" || d.State != "done")
        {
            return false;
        }
        var svc = d.Service;
        var metodo = d.Method;
        var url = d.Url ?? "";
        if (svc == "servicelayer" && metodo == "POST"
            && (url.Contains("/Login", StringComparison.Ordinal) || url.Contains("/Logout", StringComparison.Ordinal)))
        {
            return true;
        }
        if (svc == "tcli" && url.Contains("service/data/user.svc", StringComparison.Ordinal))
        {
            return true;
        }
        if (svc == "auth" && metodo == "POST")
        {
            var sinQuery = url.Split('?', 2)[0].TrimEnd('/');
            return sinQuery.EndsWith("logout", StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    /// <summary>Estado para <c>GET /api/status</c> (<c>push</c>).</summary>
    public Dictionary<string, object?> Status()
    {
        var s = _almacen.GetPurgeStats();
        return new Dictionary<string, object?>
        {
            ["enabled"] = Habilitado,
            ["backend_url"] = _url,
            ["last_pushed_id"] = s.LastPushedId,
            ["purged_unacked_total"] = s.PurgedUnackedTotal,
            ["last_success"] = _ultimoExito,
            ["last_error"] = _ultimoError,
            ["consecutive_failures"] = _fallosSeguidos,        };
    }
}
