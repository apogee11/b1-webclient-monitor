using B1Monitor.Detector.Core.Api;
using B1Monitor.Detector.Core.Availability;
using B1Monitor.Detector.Core.Capture;
using B1Monitor.Detector.Core.Config;
using B1Monitor.Detector.Core.Logs;
using B1Monitor.Detector.Core.Processes;
using B1Monitor.Detector.Core.Push;
using B1Monitor.Detector.Core.Resources;
using B1Monitor.Detector.Core.Store;

namespace B1Monitor.Detector.Core;

/// <summary>
/// Todo lo que el detector necesita del sistema operativo, inyectable para probar el anfitrión con dobles
/// (en producción lo crea el exe con IpHelper, ProcessApi y RawSocketSource).
/// </summary>
public sealed class DetectorDependencias
{
    public required ITablaTcpSistema TablaTcp { get; init; }

    public required IListenTable TablaEscucha { get; init; }

    public required IProcessSnapshotProvider Procesos { get; init; }

    public required IRemoteConnector Conector { get; init; }

    /// <summary>IPv4 asignadas al equipo (para descubrir en qué IPs capturar).</summary>
    public required Func<IEnumerable<string>> IpsDelEquipo { get; init; }

    /// <summary>Crea la fuente de paquetes a partir de las IPs elegidas (una fuente falsa o de reproducción puede ignorarlas).</summary>
    public required Func<IReadOnlyList<string>, IPacketSource> CrearFuente { get; init; }

    /// <summary>Destino de los mensajes de arranque y avisos (nunca recibe secretos).</summary>
    public Action<string> Registro { get; init; } = _ => { };
}

/// <summary>Ajustes de la ejecución que prevalecen sobre el <c>config.json</c> (<c>--host/--port/--save</c>).</summary>
public sealed class DetectorHostOpciones
{
    public string? Host { get; init; }

    public int? Puerto { get; init; }

    /// <summary>Carpeta del guardado JSONL diario (<c>--save</c>); <c>null</c> = lo que diga <c>save_dir</c>.</summary>
    public string? Guardar { get; init; }

    /// <summary>Carpeta de datos por defecto (SQLite local); <c>null</c> = <c>data</c> junto al ejecutable.</summary>
    public string? CarpetaDatos { get; init; }

    public string Version { get; init; } = "0.0.0";
}

/// <summary>
/// Ensambla las piezas del detector igual que <c>api.py::main</c>: SQLite local + anillo, motor de flujos con su captura,
/// observador del access log de gate, muestreador de recursos, sonda de disponibilidad, pusher y API local. Arranque y
/// parada en orden inverso, sin dejar hilos ni ficheros abiertos.
/// </summary>
public sealed class DetectorHost : IAsyncDisposable
{
    private static readonly HashSet<string> HostsLoopback = new(StringComparer.Ordinal) { "127.0.0.1", "localhost", "::1" };

    private readonly DetectorConfig _cfg;
    private readonly DetectorDependencias _deps;
    private readonly DetectorHostOpciones _opc;
    private EventStore? _eventos;
    private LocalStore? _local;
    private CaptureHost? _captura;
    private GateAccessLogWatcher? _logs;
    private PerfTraceLogWatcher? _perf;
    private Sampler? _muestreador;
    private AvailabilityProbe? _sonda;
    private Pusher? _pusher;
    private LocalApi? _api;
    private bool _iniciado;

    public DetectorHost(DetectorConfig config, DetectorDependencias deps, DetectorHostOpciones? opciones = null)
    {
        _cfg = config;
        _deps = deps;
        _opc = opciones ?? new DetectorHostOpciones();
    }

    /// <summary>Puerto real de la API local (tras <see cref="IniciarAsync"/>).</summary>
    public int PuertoApi => _api?.Puerto ?? 0;

    /// <summary>Interfaces (IPs u orígenes) en las que la captura quedó abierta; vacío si no se pudo abrir ninguna.</summary>
    public IReadOnlyList<string> Interfaces { get; private set; } = Array.Empty<string>();

    public async Task IniciarAsync()
    {
        if (_iniciado)
        {
            return;
        }
        _iniciado = true;
        try
        {
            await ArrancarAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            await DetenerAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task ArrancarAsync()
    {
        var cfg = _cfg;
        var host = string.IsNullOrEmpty(_opc.Host) ? cfg.ListenHost : _opc.Host;
        var puerto = _opc.Puerto ?? cfg.ListenPort;
        var datos = _opc.CarpetaDatos ?? Path.Combine(AppContext.BaseDirectory, "data");
        var guardar = _opc.Guardar ?? (string.IsNullOrEmpty(cfg.SaveDir) ? null : cfg.SaveDir);
        var estricto = HostsLoopback.Contains(host);
        if (!estricto)
        {
            _deps.Registro($"WARNING: listening on {host}. Captured bodies include passwords and tokens; " +
                           "anyone with access to this port and the token will see them.");
        }

        var rutaBd = string.IsNullOrEmpty(cfg.StorePath) ? Path.Combine(datos, "detector.sqlite") : cfg.StorePath;
        _eventos = new EventStore(rutaBd, cfg.StoreMaxEvents);
        _deps.Registro($"Event store: {rutaBd} (max {_eventos.MaxEvents})");
        _local = new LocalStore(cfg.RingEvents, cfg.RingBytesBudget, guardar, _eventos, cfg.ResourceHistory, _eventos.MaxId() + 1);

        var puertoServicio = new Dictionary<int, string>();
        foreach (var (nombre, s) in cfg.Services)
        {
            foreach (var p in s.Ports)
            {
                puertoServicio[p] = nombre;
            }
        }
        var procesos = new ProcMap(puertoServicio, _deps.TablaTcp);
        var motor = new FlowEngine(new FlowEngineOptions { MaxBodyBytes = cfg.MaxBodyBytes, Services = cfg.Services }, _local, procesos);

        var sniffer = cfg.Capture.Sniffer;
        if (sniffer)
        {
            var (ips, errorIps) = CaptureIps.Descubrir(cfg.OpcionesCaptura(), _deps.TablaTcp, _deps.IpsDelEquipo());
            motor.FijarIpsLocales(ips);
            _captura = new CaptureHost(motor, _deps.CrearFuente(ips), procesos);
            _captura.Iniciar();
            if (errorIps is not null)
            {
                motor.UltimoError = errorIps;
            }
            Interfaces = motor.Sockets.ToList();
        }
        else
        {
            _deps.Registro("Log mode: no sniffer (capture.sniffer=false): no raw socket is opened. Calls are attributed from the Web Client perf-trace " +
                           "logs; there will be no headers or bodies. For the sniffer: capture.sniffer=true and run as Administrator/SYSTEM.");
        }
        var avisos = new List<string>();
        if (!sniffer)
        {
            avisos.Add("No sniffer: no headers or bodies, and no traffic from other Service Layer clients; only what the perf-trace logs record.");
        }

        _logs = new GateAccessLogWatcher(_local, cfg.WebclientLogs, registro: _deps.Registro);
        _logs.Iniciar();
        if (cfg.PerfTrace.Enabled)
        {
            if (!Directory.Exists(cfg.WebclientLogs))
            {
                avisos.Add($"The Web Client log folder ({cfg.WebclientLogs}) does not exist: no call can be attributed" +
                           (sniffer ? "." : " (and there is no sniffer)."));
            }
            _perf = new PerfTraceLogWatcher(_local, cfg.WebclientLogs, cfg.PerfTrace, cfg.Services, sniffer, registro: _deps.Registro);
            _perf.Iniciar();
        }
        else
        {
            avisos.Add("perf_trace.enabled=false: perf-trace logs are not followed.");
        }
        _muestreador = new Sampler(_local, cfg.Services, procesos, motor, _deps.Procesos, cfg.ResourceInterval);
        _muestreador.Iniciar();
        _sonda = new AvailabilityProbe(cfg.Availability, cfg.Services, _deps.TablaEscucha, _deps.Conector);
        _sonda.Iniciar();
        _pusher = new Pusher(string.IsNullOrEmpty(cfg.Name) ? "detector" : cfg.Name, _eventos, cfg.Token, cfg.Services, cfg.Push,
            _opc.Version, _local, _sonda, _deps.Registro);
        _pusher.Iniciar();

        var captura = _captura;
        var local = _local;
        var pusher = _pusher;
        var perf = _perf;
        var muestreador = _muestreador;
        _api = new LocalApi(new LocalApiOptions
        {
            Host = host,
            Port = puerto,
            Name = cfg.Name,
            Token = cfg.Token,
            EventsPageLimit = cfg.EventsPageLimit,
            ResourcesPageLimit = cfg.ResourcesPageLimit,
            ExportMaxEvents = cfg.ExportMaxEvents,
            EstrictoLoopback = estricto,
        }, _local, cfg.Services, () => EstadoCaptura(captura, motor, local, perf, sniffer, avisos, muestreador), pusher.Status);
        await _api.IniciarAsync().ConfigureAwait(false);

        _deps.Registro("Interfaces capturadas: " + (!sniffer ? "ninguna (modo logs)" : Interfaces.Count == 0 ? "NINGUNA" : string.Join(", ", Interfaces)) +
                       $" | API: http://{host}:{_api.Puerto} (Authorization: Bearer <token>)");
        if (sniffer && Interfaces.Count == 0)
        {
            _deps.Registro("ERROR: no capture interface. Run as Administrator.");
        }
        if (motor.UltimoError is { } aviso)
        {
            _deps.Registro(aviso);
        }
    }

    /// <summary>
    /// Estado de <c>GET /api/status</c>: con sniffer el del motor y la cola; sin él, el del motor (vacío) más <c>sniffer=false</c>.
    /// Siempre lleva <c>sniffer</c>, <c>mode</c>, <c>perf_trace</c> y los <c>warnings</c> de lo que no está disponible.
    /// </summary>
    private static Dictionary<string, object?> EstadoCaptura(CaptureHost? captura, FlowEngine motor, LocalStore local,
        PerfTraceLogWatcher? perf, bool sniffer, List<string> avisos, Sampler? muestreador)
    {
        Dictionary<string, object?> s;
        if (captura is not null)
        {
            s = captura.Status(local);
        }
        else
        {
            s = motor.Status();
            s["queue"] = 0L;
            s["dropped"] = 0L;
            s["stored"] = (long)local.EnAnillo;
            s["total_events"] = local.Total;
            s["ring_mb"] = Resources.PyMath.Round(local.Bytes / 1048576.0, 1);
        }
        s["sniffer"] = sniffer;
        s["mode"] = sniffer ? "sniffer+logs" : "logs";
        s["perf_trace"] = perf?.Estado() ?? new Dictionary<string, object?> { ["enabled"] = false };
        var todos = avisos.ToList();
        if (muestreador is { ServiciosSinLectura.Count: > 0 } m)
        {
            todos.Add($"Incomplete resources: no permission to read some process of {string.Join(", ", m.ServiciosSinLectura)} " +
                      "(the detector does not run as Administrator/SYSTEM); its CPU/memory is partial.");
        }
        if (perf?.UltimoError is { } fallo)
        {
            todos.Add(fallo);
        }
        s["warnings"] = todos.Cast<object?>().ToList();
        return s;
    }

    /// <summary>Para todo en orden inverso al arranque y libera la BD y la captura. Se puede llamar varias veces.</summary>
    public async Task DetenerAsync()
    {
        if (_api is not null)
        {
            await _api.DisposeAsync().ConfigureAwait(false);
            _api = null;
        }
        _pusher?.Dispose();
        _pusher = null;
        _sonda?.Dispose();
        _sonda = null;
        _muestreador?.Dispose();
        _muestreador = null;
        _perf?.Dispose();
        _perf = null;
        _logs?.Dispose();
        _logs = null;
        _captura?.Dispose();
        _captura = null;
        _local?.Cerrar();
        _local = null;
        _eventos?.Dispose();
        _eventos = null;
        _iniciado = false;
    }

    public async ValueTask DisposeAsync() => await DetenerAsync().ConfigureAwait(false);
}
