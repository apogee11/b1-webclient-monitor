using B1Monitor.Contracts;
using B1Monitor.Detector.Core.Capture;

namespace B1Monitor.Detector.Core.Resources;

public sealed record ProcInfo(int Ppid, int Threads, string Exe);

/// <summary>Lectura de un proceso: tiempos en unidades de 100 ns (FILETIME), memoria y E/S en bytes.</summary>
public sealed record ProcRead(long Cpu, long Created, long Ws, long Priv, long Handles, long IoRead, long IoWrite);

/// <summary>Datos del sistema operativo que necesita el muestreador (Toolhelp32, GetProcessTimes... en Windows).</summary>
public interface IProcessSnapshotProvider
{
    int Ncpu { get; }

    /// <summary>pid -&gt; (pid padre, hilos, exe).</summary>
    Dictionary<int, ProcInfo> ListProcesses();

    /// <summary>Lectura del proceso, o <c>null</c> si no se puede abrir.</summary>
    ProcRead? Read(int pid);

    /// <summary>(tiempo ocioso, tiempo total) acumulados del sistema, en 100 ns.</summary>
    (long Idle, long Total) SystemTimes();

    /// <summary>(memoria física total, memoria física usada) en bytes.</summary>
    (long Total, long Used) Memory();
}

/// <summary>
/// Muestreo de recursos por servicio (CONTRATOS §4). Un servicio = árbol de procesos cuya raíz escucha en alguno de sus
/// puertos. Port literal de <c>resources.Sampler</c>: CPU en % de la máquina (<c>delta_cpu_seg / dt / ncpu * 100</c>),
/// E/S y red como tasas por segundo, redondeos como <c>round()</c> de Python. Solo lectura.
/// </summary>
public sealed class Sampler : IDisposable
{
    private const double SegundosDesdeFiletimeAEpoch = 11644473600.0;

    private readonly IEventSink _destino;
    private readonly IReadOnlyDictionary<string, ServicioCatalogo> _servicios;
    private readonly IConnectionTable _conexiones;
    private readonly IServiceCounters _contadores;
    private readonly IProcessSnapshotProvider _so;
    private readonly Func<double> _reloj;
    private readonly double _intervalo;
    private readonly int _ncpu;
    private Dictionary<int, (long Cpu, long IoR, long IoW)> _prevPid = new();
    private (long Idle, long Total) _prevSys;
    private readonly Dictionary<string, (long In, long Out, long Resp)> _prevNet = new();
    private double _prevT;
    private Dictionary<int, List<int>> _hijos = new();
    private CancellationTokenSource? _parada;
    private Task? _tarea;

    public string? UltimoError { get; private set; }

    /// <summary>
    /// Servicios con algún proceso que no se pudo abrir en la última muestra (sin permiso: p. ej. el detector corre sin Administrador y
    /// el proceso es de otra cuenta protegida). Sus recursos salen incompletos; el estado del detector lo avisa, nunca en silencio.
    /// </summary>
    public IReadOnlyList<string> ServiciosSinLectura { get; private set; } = Array.Empty<string>();

    public Sampler(IEventSink destino, IReadOnlyDictionary<string, ServicioCatalogo> servicios, IConnectionTable conexiones,
        IServiceCounters contadores, IProcessSnapshotProvider so, double intervalo = 2.0, Func<double>? reloj = null)
    {
        _destino = destino;
        _servicios = servicios;
        _conexiones = conexiones;
        _contadores = contadores;
        _so = so;
        _intervalo = intervalo;
        _reloj = reloj ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0);
        _ncpu = Math.Max(1, so.Ncpu);
        _prevSys = so.SystemTimes();
        _prevT = _reloj();
    }

    private HashSet<int> Arbol(IEnumerable<int> raices, Dictionary<int, ProcInfo> procs)
    {
        var visto = new HashSet<int>();
        var pila = new Stack<int>(raices.Where(procs.ContainsKey));
        while (pila.Count > 0)
        {
            var x = pila.Pop();
            if (!visto.Add(x))
            {
                continue;
            }
            if (_hijos.TryGetValue(x, out var hs))
            {
                foreach (var h in hs)
                {
                    pila.Push(h);
                }
            }
        }
        return visto;
    }

    private Dictionary<string, HashSet<int>> PidsPorServicio(Dictionary<int, ProcInfo> procs)
    {
        _hijos = new Dictionary<int, List<int>>();
        foreach (var (pid, info) in procs)
        {
            if (!_hijos.TryGetValue(info.Ppid, out var l))
            {
                _hijos[info.Ppid] = l = new List<int>();
            }
            l.Add(pid);
        }
        var salida = new Dictionary<string, HashSet<int>>();
        foreach (var (svc, cfg) in _servicios)
        {
            var raices = new HashSet<int>();
            foreach (var p in cfg.Ports)
            {
                if (_conexiones.Listeners.TryGetValue(p, out var pids))
                {
                    raices.UnionWith(pids);
                }
            }
            salida[svc] = Arbol(raices, procs);
        }
        return salida;
    }

    private Dictionary<string, NodoServiceLayer> NodosServiceLayer(Dictionary<int, ProcInfo> procs,
        Dictionary<int, ProcRead> cache, double dt)
    {
        var salida = new Dictionary<string, NodoServiceLayer>();
        if (!_servicios.TryGetValue("servicelayer", out var cfg))
        {
            return salida;
        }
        foreach (var port in cfg.Ports)
        {
            if (port == 50000)
            {
                continue;
            }
            _conexiones.Listeners.TryGetValue(port, out var raices);
            var pids = Arbol(raices ?? new HashSet<int>(), procs).Where(cache.ContainsKey).ToList();
            double cpu = 0.0;
            foreach (var pid in pids)
            {
                if (_prevPid.TryGetValue(pid, out var prev))
                {
                    cpu += Math.Max(0, cache[pid].Cpu - prev.Cpu) / 1e7;
                }
            }
            salida[port.ToString(System.Globalization.CultureInfo.InvariantCulture)] = new NodoServiceLayer
            {
                Up = raices is { Count: > 0 },
                N = pids.Count,
                Cpu = PyMath.Round(cpu / dt / _ncpu * 100, 2),
                Ws = pids.Sum(p => cache[p].Ws),
            };
        }
        return salida;
    }

    /// <summary>Toma una muestra con el reloj indicado (o el actual) y la devuelve; no la difunde.</summary>
    public MuestraRecursos Muestrear(double? ahoraPrueba = null)
    {
        _conexiones.Refresh(true);
        var procs = _so.ListProcesses();
        var grupos = PidsPorServicio(procs);
        var ahora = ahoraPrueba ?? _reloj();
        var dt = Math.Max(ahora - _prevT, 0.001);
        var connPorPid = new Dictionary<int, int>();
        foreach (var pid in _conexiones.ConnectionPids)
        {
            connPorPid[pid] = connPorPid.GetValueOrDefault(pid) + 1;
        }
        var sysAhora = _so.SystemTimes();
        var dTotal = sysAhora.Total - _prevSys.Total;
        var sysCpu = dTotal > 0 ? 100.0 * (1 - (double)(sysAhora.Idle - _prevSys.Idle) / dTotal) : 0.0;
        var (totalMem, usadaMem) = _so.Memory();

        var svcSalida = new Dictionary<string, RecursosServicio>();
        var nuevosPrev = new Dictionary<int, (long, long, long)>();
        var cache = new Dictionary<int, ProcRead>();
        var sinLectura = new List<string>();
        foreach (var (svc, pids) in grupos)
        {
            var a = new RecursosServicio();
            double cpuSeg = 0.0;
            double ior = 0.0;
            double iow = 0.0;
            long? masAntiguo = null;
            foreach (var pid in pids)
            {
                var r = _so.Read(pid);
                if (r is null)
                {
                    if (!sinLectura.Contains(svc))
                    {
                        sinLectura.Add(svc);
                    }
                    continue;
                }
                cache[pid] = r;
                a.N++;
                a.Ws += r.Ws;
                a.Priv += r.Priv;
                a.Hnd += r.Handles;
                a.Thr += procs[pid].Threads;
                a.Conn += connPorPid.GetValueOrDefault(pid);
                masAntiguo = masAntiguo is null ? r.Created : Math.Min(masAntiguo.Value, r.Created);
                if (_prevPid.TryGetValue(pid, out var p))
                {
                    cpuSeg += Math.Max(0, r.Cpu - p.Cpu) / 1e7;
                    ior += Math.Max(0, r.IoRead - p.IoR);
                    iow += Math.Max(0, r.IoWrite - p.IoW);
                }
                nuevosPrev[pid] = (r.Cpu, r.IoRead, r.IoWrite);
            }
            a.Cpu = PyMath.Round(cpuSeg / dt / _ncpu * 100, 2);
            a.CpuCore = PyMath.Round(a.Cpu * _ncpu, 1);
            a.Ior = PyMath.RoundInt(ior / dt);
            a.Iow = PyMath.RoundInt(iow / dt);
            if (masAntiguo is { } creado && creado != 0)
            {
                a.Up = Math.Max(0, (long)(ahora - (creado / 1e7 - SegundosDesdeFiletimeAEpoch)));
            }
            a.Pids = pids.Order().Take(24).Select(x => (long)x).ToList();
            var st = _contadores.Get(svc);
            var pn = _prevNet.TryGetValue(svc, out var guardado) ? guardado : (In: st.BytesIn, Out: st.BytesOut, Resp: st.Responses);
            a.Rx = PyMath.RoundInt((st.BytesIn - pn.In) / dt);
            a.Tx = PyMath.RoundInt((st.BytesOut - pn.Out) / dt);
            a.Rps = PyMath.Round((st.Responses - pn.Resp) / dt, 2);
            _prevNet[svc] = (st.BytesIn, st.BytesOut, st.Responses);
            svcSalida[svc] = a;
        }
        var slnodes = NodosServiceLayer(procs, cache, dt);     // antes de sustituir _prevPid
        _prevPid = nuevosPrev.ToDictionary(kv => kv.Key, kv => kv.Value);
        _prevSys = sysAhora;
        _prevT = ahora;
        ServiciosSinLectura = sinLectura;
        return new MuestraRecursos
        {
            T = ahora,
            Sys = new RecursosSistema { Cpu = PyMath.Round(sysCpu, 1), MemUsed = usadaMem, MemTotal = totalMem, Ncpu = _ncpu },
            Svc = svcSalida,
            SlNodes = slnodes,
        };
    }

    public void Iniciar()
    {
        if (_tarea is not null)
        {
            return;
        }
        _parada = new CancellationTokenSource();
        var ct = _parada.Token;
        _tarea = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                var t0 = _reloj();
                try
                {
                    _destino.Broadcast("res", Muestrear());
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    UltimoError = e.GetType().Name + ": " + e.Message;       // el muestreo nunca debe tumbar el servicio
                }
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(Math.Max(0.2, _intervalo - (_reloj() - t0))), ct).ConfigureAwait(false);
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
