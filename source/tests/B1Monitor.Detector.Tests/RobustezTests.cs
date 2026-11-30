using System.Globalization;
using B1Monitor.Contracts;
using B1Monitor.Detector.Core.Capture;
using B1Monitor.Detector.Core.Logs;

namespace B1Monitor.Detector.Tests;

/// <summary>Las tareas de fondo de la captura no mueren por un fallo inesperado: lo anotan y siguen.</summary>
public sealed class RobustezTests : IDisposable
{
    private sealed class FuenteManual : IPacketSource
    {
        public Action<double, byte[]>? Entrega { get; private set; }

        public IReadOnlyList<string> Sockets { get; } = [];

        public string? Aviso => null;

        public void Iniciar(Action<double, byte[]> alRecibir, Func<int, bool> puertoVigilado) => Entrega = alRecibir;

        public void Detener()
        {
        }

        public void Dispose()
        {
        }
    }

    private sealed class ProcesosQueFallan : IConnectionTable
    {
        public int Refrescos;

        public void Refresh(bool forzar = false)
        {
            Interlocked.Increment(ref Refrescos);
            throw new InvalidOperationException("la API de procesos falló");
        }

        public bool IsListener(int puerto) => false;

        public (string? Etiqueta, int? Pid) Owner(string ip, int puerto) => (null, null);

        public IReadOnlyDictionary<int, IReadOnlySet<int>> Listeners { get; } = new Dictionary<int, IReadOnlySet<int>>();

        public IReadOnlyCollection<int> ConnectionPids => [];
    }

    private sealed class DestinoQueFalla(Func<bool> debeFallar) : IEventSink
    {
        private long _n;

        public int Difusiones;

        public long NewId() => ++_n;

        public void Publish(Evento evento)
        {
            if (debeFallar())
            {
                throw new NotSupportedException("el destino falló");
            }
        }

        public void Broadcast(string tipo, object? carga)
        {
            Interlocked.Increment(ref Difusiones);
            if (debeFallar())
            {
                throw new NotSupportedException("la difusión falló");
            }
        }
    }

    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "b1mon_rob_" + Guid.NewGuid().ToString("N")[..8]);

    public RobustezTests() => Directory.CreateDirectory(_tmp);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_tmp, true);
        }
        catch (IOException)
        {
            // temporal
        }
    }

    private static async Task Esperar(Func<bool> condicion)
    {
        var limite = DateTime.UtcNow.AddSeconds(8);
        while (!condicion() && DateTime.UtcNow < limite)
        {
            await Task.Delay(20);
        }
        Assert.True(condicion(), "No se cumplió la condición a tiempo.");
    }

    [Fact]
    public async Task CaptureHost_SiRefrescarProcesosFalla_LoAnotaYSigueConsumiendoPaquetes()
    {
        var procesos = new ProcesosQueFallan();
        var motor = new FlowEngine(new FlowEngineOptions(), new DestinoQueFalla(() => false), procesos);
        var fuente = new FuenteManual();
        using var host = new CaptureHost(motor, fuente, procesos);
        host.Iniciar();

        fuente.Entrega!(100.0, new byte[40]);
        fuente.Entrega!(200.0, new byte[40]);                   // otro refresco fallido dos segundos de captura después
        fuente.Entrega!(201.0, new byte[40]);
        await Esperar(() => motor.Paquetes == 3);

        Assert.Equal(2, procesos.Refrescos);
        Assert.Contains("process table", motor.UltimoError);
    }

    [Fact]
    public async Task CaptureHost_SiLaDifusionDeEstadoFalla_ElMantenimientoSigueVivo()
    {
        var destino = new DestinoQueFalla(() => true);
        var motor = new FlowEngine(new FlowEngineOptions(), destino, new ProcesosQueFallan());
        using var host = new CaptureHost(motor, new FuenteManual(), new ProcesosQueFallan());
        host.Iniciar();

        await Esperar(() => destino.Difusiones >= 2);           // un ciclo por segundo: sobrevivió al primer fallo

        Assert.Contains("maintenance", motor.UltimoError);
    }

    [Fact]
    public void GateAccessLogWatcher_SiElBarridoFallaSinEsperarlo_NoPropagaYAnotaUnaVez()
    {
        var fallar = false;
        var destino = new DestinoQueFalla(() => fallar);
        var registro = new List<string>();
        var w = new GateAccessLogWatcher(destino, _tmp, registro: registro.Add);
        var ruta = Path.Combine(_tmp, "gate-access-2026-10-09-0.log");
        File.WriteAllText(ruta, "");
        w.EscanearProtegido();                                   // primer barrido: se coloca al final del fichero
        var ahora = DateTime.UtcNow.ToString("dd/MMM/yyyy:HH:mm:ss", CultureInfo.InvariantCulture);
        File.AppendAllText(ruta, $"2026-10-09 AccessLog - 10.0.0.1 - - [{ahora} +0000] \"GET /tcli/x HTTP/1.1\" 200 10 5\n");
        fallar = true;

        w.EscanearProtegido();
        File.AppendAllText(ruta, $"2026-10-09 AccessLog - 10.0.0.1 - - [{ahora} +0000] \"GET /tcli/y HTTP/1.1\" 200 10 5\n");
        w.EscanearProtegido();

        Assert.Contains("el destino falló", w.UltimoError);
        Assert.Single(registro);
    }
}
