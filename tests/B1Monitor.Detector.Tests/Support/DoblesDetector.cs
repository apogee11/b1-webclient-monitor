using B1Monitor.Detector.Core;
using B1Monitor.Detector.Core.Availability;
using B1Monitor.Detector.Core.Capture;
using B1Monitor.Detector.Core.Processes;
using B1Monitor.Detector.Core.Resources;

namespace B1Monitor.Detector.Tests.Support;

/// <summary>Fuente de paquetes que no captura nada: solo anota si se la arrancó, paró y liberó.</summary>
public sealed class FuenteFalsa : IPacketSource
{
    public IReadOnlyList<string> Sockets { get; } = new[] { "falsa" };

    public string? Aviso => null;

    public bool Iniciada { get; private set; }

    public bool Detenida { get; private set; }

    public bool Liberada { get; private set; }

    public void Iniciar(Action<double, byte[]> alRecibir, Func<int, bool> puertoVigilado) => Iniciada = true;

    public void Detener() => Detenida = true;

    public void Dispose() => Liberada = true;
}

/// <summary>Sistema operativo ficticio: sin conexiones, sin procesos y sin puertos en escucha.</summary>
public sealed class SistemaFalso : ITablaTcpSistema, IListenTable, IProcessSnapshotProvider, IRemoteConnector
{
    public int Ncpu => 4;

    public List<FilaTcp> LeerTabla() => new();

    public string? NombreEjecutable(int pid) => null;

    public HashSet<int>? PuertosEnEscucha() => new();

    public Dictionary<int, ProcInfo> ListProcesses() => new();

    public ProcRead? Read(int pid) => null;

    public (long Idle, long Total) SystemTimes() => (0, 1);

    public (long Total, long Used) Memory() => (1, 0);

    public bool Conectar(string host, int puerto, TimeSpan espera) => false;

    /// <summary>Dependencias del anfitrión con este sistema ficticio y la fuente de paquetes dada.</summary>
    public static DetectorDependencias Dependencias(IPacketSource fuente, Action<string>? registro = null)
    {
        var so = new SistemaFalso();
        return new DetectorDependencias
        {
            TablaTcp = so,
            TablaEscucha = so,
            Procesos = so,
            Conector = so,
            IpsDelEquipo = () => new[] { "127.0.0.1" },
            CrearFuente = _ => fuente,
            Registro = registro ?? (_ => { }),
        };
    }
}
