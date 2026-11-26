using B1Monitor.Detector.Core.Capture;

namespace B1Monitor.Detector.Core.Processes;

/// <summary>Una fila de la tabla TCP del sistema (<c>MIB_TCPROW_OWNER_PID</c>): estado 2 = LISTEN.</summary>
public readonly record struct FilaTcp(int Estado, string IpLocal, int PuertoLocal, string IpRemota, int PuertoRemoto, int Pid);

/// <summary>Origen de la tabla de conexiones y de los nombres de ejecutable (iphlpapi/kernel32 en Windows).</summary>
public interface ITablaTcpSistema
{
    List<FilaTcp> LeerTabla();

    string? NombreEjecutable(int pid);
}

/// <summary>
/// Resolución puerto -&gt; proceso y puertos en escucha (port de <c>procmap.ProcMap</c>). «Etiqueta» = nombre del servicio si el
/// proceso escucha en un puerto del catálogo; si no, el nombre del ejecutable; si no se sabe, <c>pidNNN</c>.
/// </summary>
public sealed class ProcMap : IConnectionTable
{
    private const int Escucha = 2;
    private const double RefrescoMinimo = 0.03;

    private readonly object _cerrojo = new();
    private readonly IReadOnlyDictionary<int, string> _puertoServicio;
    private readonly ITablaTcpSistema _tabla;
    private readonly Func<double> _reloj;
    private Dictionary<(string, int), int> _porLocal = new();
    private Dictionary<int, IReadOnlySet<int>> _escuchas = new();
    private readonly Dictionary<int, string> _etiquetaPid = new();
    private double _ultimo;

    public ProcMap(IReadOnlyDictionary<int, string> puertoServicio, ITablaTcpSistema tabla, Func<double>? reloj = null)
    {
        _puertoServicio = puertoServicio;
        _tabla = tabla;
        _reloj = reloj ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0);
        Refresh(true);
    }

    public void Refresh(bool forzar = false)
    {
        var ahora = _reloj();
        if (!forzar && ahora - _ultimo < RefrescoMinimo)
        {
            return;
        }
        _ultimo = ahora;
        var filas = _tabla.LeerTabla();
        var porLocal = new Dictionary<(string, int), int>();
        var escuchas = new Dictionary<int, HashSet<int>>();
        var etiquetas = new Dictionary<int, string>();
        foreach (var f in filas)
        {
            if (f.Estado == Escucha)
            {
                if (!escuchas.TryGetValue(f.PuertoLocal, out var set))
                {
                    escuchas[f.PuertoLocal] = set = new HashSet<int>();
                }
                set.Add(f.Pid);
                if (_puertoServicio.TryGetValue(f.PuertoLocal, out var svc))
                {
                    etiquetas[f.Pid] = svc;
                }
            }
            else
            {
                porLocal[(f.IpLocal, f.PuertoLocal)] = f.Pid;
            }
        }
        lock (_cerrojo)
        {
            _porLocal = porLocal;
            _escuchas = escuchas.ToDictionary(kv => kv.Key, kv => (IReadOnlySet<int>)kv.Value);
            foreach (var (pid, et) in etiquetas)
            {
                _etiquetaPid[pid] = et;
            }
        }
    }

    public bool IsListener(int puerto)
    {
        lock (_cerrojo)
        {
            return _escuchas.ContainsKey(puerto);
        }
    }

    public (string? Etiqueta, int? Pid) Owner(string ip, int puerto)
    {
        int pid;
        lock (_cerrojo)
        {
            if (!_porLocal.TryGetValue((ip, puerto), out pid) || pid <= 0)
            {
                pid = -1;
            }
        }
        if (pid < 0)
        {
            Refresh();
            lock (_cerrojo)
            {
                // pid 0 (p. ej. TIME_WAIT) cuenta como no encontrado, igual que el «or» de Python
                if (!(_porLocal.TryGetValue((ip, puerto), out pid) && pid > 0)
                    && !(_porLocal.TryGetValue(("0.0.0.0", puerto), out pid) && pid > 0))
                {
                    return (null, null);
                }
            }
        }
        lock (_cerrojo)
        {
            if (!_etiquetaPid.TryGetValue(pid, out var etiqueta))
            {
                etiqueta = _tabla.NombreEjecutable(pid) ?? ("pid" + pid.ToString(System.Globalization.CultureInfo.InvariantCulture));
                _etiquetaPid[pid] = etiqueta;
            }
            return (etiqueta, pid);
        }
    }

    public IReadOnlyDictionary<int, IReadOnlySet<int>> Listeners
    {
        get
        {
            lock (_cerrojo)
            {
                return _escuchas;
            }
        }
    }

    public IReadOnlyCollection<int> ConnectionPids
    {
        get
        {
            lock (_cerrojo)
            {
                return _porLocal.Values.ToList();
            }
        }
    }
}
