using System.Text.Json;
using B1Monitor.Detector.Core;
using B1Monitor.Detector.Core.Availability;
using B1Monitor.Detector.Core.Capture;
using B1Monitor.Detector.Core.Processes;
using B1Monitor.Detector.Core.Resources;

namespace B1Monitor.Detector.Tests.Support;

/// <summary>
/// Sistema operativo ficticio descrito por el <c>.meta.json</c> de un escenario de paquetes: puertos en escucha, propietarios
/// de los sockets (nombre y pid) e IPs del equipo. Lo mismo que simula <c>_stubs.FakeProcMap</c> para el detector Python.
/// </summary>
public sealed class SistemaEscenario : ITablaTcpSistema, IListenTable, IProcessSnapshotProvider, IRemoteConnector
{
    private const int PidEscucha = 90000;
    private readonly HashSet<int> _escuchas;
    private readonly List<FilaTcp> _filas = new();
    private readonly Dictionary<int, string> _nombres = new();

    public SistemaEscenario(JsonElement meta)
    {
        _escuchas = meta.GetProperty("listeners").EnumerateArray().Select(p => p.GetInt32()).ToHashSet();
        var n = 0;
        foreach (var puerto in _escuchas)
        {
            _filas.Add(new FilaTcp(2, "0.0.0.0", puerto, "0.0.0.0", 0, PidEscucha + n++));
        }
        foreach (var dueno in meta.GetProperty("owners").EnumerateObject())
        {
            var corte = dueno.Name.LastIndexOf(':');
            var pid = dueno.Value[1].GetInt32();
            _filas.Add(new FilaTcp(5, dueno.Name[..corte], int.Parse(dueno.Name[(corte + 1)..]), "0.0.0.0", 0, pid));
            _nombres[pid] = dueno.Value[0].GetString()!;
        }
        IpsLocales = meta.GetProperty("local_ips").EnumerateArray().Select(x => x.GetString()!).ToList();
    }

    public IReadOnlyList<string> IpsLocales { get; }

    public int Ncpu => 4;

    public List<FilaTcp> LeerTabla() => _filas.ToList();

    public string? NombreEjecutable(int pid) => _nombres.GetValueOrDefault(pid);

    public HashSet<int>? PuertosEnEscucha() => _escuchas.ToHashSet();

    public Dictionary<int, ProcInfo> ListProcesses() => new();

    public ProcRead? Read(int pid) => null;

    public (long Idle, long Total) SystemTimes() => (0, 1);

    public (long Total, long Used) Memory() => (4_000_000_000, 1_000_000_000);

    public bool Conectar(string host, int puerto, TimeSpan espera) => false;

    public DetectorDependencias Dependencias(IPacketSource fuente) => new()
    {
        TablaTcp = this,
        TablaEscucha = this,
        Procesos = this,
        Conector = this,
        IpsDelEquipo = () => IpsLocales,
        CrearFuente = _ => fuente,
        Registro = _ => { },
    };
}
