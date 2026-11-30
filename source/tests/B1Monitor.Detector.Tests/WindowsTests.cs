using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using B1Monitor.Contracts;
using B1Monitor.Detector.Core.Capture;
using B1Monitor.Detector.Core.Processes;
using B1Monitor.Detector.Core.Resources;
using B1Monitor.Detector.Core.Store;
using B1Monitor.Detector.Tests.Support;
using B1Monitor.Detector.Windows;

namespace B1Monitor.Detector.Tests;

/// <summary>A12: capa Windows. Las pruebas normales miden layouts y parseo; las «Real» usan la API de este equipo y raw sockets (Administrador).</summary>
public class WindowsTests
{
    [Fact]
    public void MibTcpRowOwnerPid_Mide24Bytes() => Assert.Equal(24, Marshal.SizeOf<MibTcpRowOwnerPid>());

    [Fact]
    public void TamanosDeEstructurasWin32_SonLosDeLaApi()
    {
        Assert.Equal(IntPtr.Size == 8 ? 568 : 556, Marshal.SizeOf<ProcessApi.ProcessEntry32W>());
        Assert.Equal(8, Marshal.SizeOf<ProcessApi.FileTime>());
        Assert.Equal(48, Marshal.SizeOf<ProcessApi.IoCounters>());
        Assert.Equal(64, Marshal.SizeOf<ProcessApi.MemStatus>());
        Assert.Equal(IntPtr.Size == 8 ? 80 : 44, Marshal.SizeOf<ProcessApi.MemCounters>());
    }

    private static byte[] Fila(uint estado, uint la, uint lp, uint ra, uint rp, uint pid)
    {
        var b = new byte[24];
        foreach (var (v, i) in new[] { estado, la, lp, ra, rp, pid }.Select((v, i) => (v, i)))
        {
            BitConverter.GetBytes(v).CopyTo(b, i * 4);
        }
        return b;
    }

    [Fact]
    public void ParsearTabla_SobreBufferSintetico_DaIpsPuertosYPid()
    {
        // 127.0.0.1 en DWORD = 0x0100007F; puerto 9902 (0x26AE) en orden de red = 0xAE26
        var buf = new List<byte>(BitConverter.GetBytes(3u));
        buf.AddRange(Fila(2, 0, 0xAE26, 0, 0, 100));
        buf.AddRange(Fila(5, 0x0100007F, 0x51C3 /* 50001 = 0xC351 -> 0x51C3 */, 0x0100007F, 0xAE26, 200));
        buf.AddRange(Fila(5, 0xA500A8C0 /* 192.168.0.165 */, 0x5000 /* 80 */, 0x0A00000A, 0xBB01 /* 443 */, 300));
        var filas = IpHelper.ParsearTabla(buf.ToArray());
        Assert.Equal(3, filas.Count);
        Assert.Equal(new FilaTcp(2, "0.0.0.0", 9902, "0.0.0.0", 0, 100), filas[0]);
        Assert.Equal(new FilaTcp(5, "127.0.0.1", 50001, "127.0.0.1", 9902, 200), filas[1]);
        Assert.Equal(new FilaTcp(5, "192.168.0.165", 80, "10.0.0.10", 443, 300), filas[2]);
    }

    [Fact]
    public void ParsearTabla_Truncada_NoLanza()
    {
        var buf = new List<byte>(BitConverter.GetBytes(5u));
        buf.AddRange(Fila(2, 0, 0xAE26, 0, 0, 100));
        Assert.Single(IpHelper.ParsearTabla(buf.ToArray()));
        Assert.Empty(IpHelper.ParsearTabla(new byte[2]));
    }

    [Fact]
    public void ProcMap_EtiquetaPorServicioOEjecutable_YRefrescaSiNoEncuentra()
    {
        var tabla = new TablaFalsa();
        tabla.Filas.Add(new FilaTcp(2, "0.0.0.0", 9902, "0.0.0.0", 0, 100));
        var reloj = 1000.0;
        var pm = new ProcMap(new Dictionary<int, string> { [9902] = "tcli" }, tabla, () => reloj += 1.0);   // cada consulta avanza 1 s: nunca se omite el refresco
        Assert.True(pm.IsListener(9902));
        Assert.False(pm.IsListener(1));
        tabla.Filas.Add(new FilaTcp(5, "127.0.0.1", 50001, "127.0.0.1", 9902, 100));
        tabla.Filas.Add(new FilaTcp(5, "127.0.0.1", 50002, "127.0.0.1", 9902, 777));
        tabla.Nombres[777] = "curl.exe";
        Assert.Equal(("tcli", 100), pm.Owner("127.0.0.1", 50001));          // refresca solo y usa la etiqueta del servicio
        Assert.Equal(("curl.exe", 777), pm.Owner("127.0.0.1", 50002));
        Assert.Equal((null, null), pm.Owner("127.0.0.1", 59999));
        tabla.Filas.Add(new FilaTcp(5, "0.0.0.0", 40000, "0.0.0.0", 0, 888));
        Assert.Equal(("pid888", 888), pm.Owner("10.0.0.1", 40000));        // cae al comodín 0.0.0.0 y a «pidNNN»
    }

    private sealed class TablaFalsa : ITablaTcpSistema
    {
        public List<FilaTcp> Filas { get; } = new();

        public Dictionary<int, string> Nombres { get; } = new();

        public List<FilaTcp> LeerTabla() => Filas.ToList();

        public string? NombreEjecutable(int pid) => Nombres.GetValueOrDefault(pid);
    }

    [Fact]
    public void CaptureIps_ExplicitoVacio_DaErrorYNoAutodescubre()
    {
        var (ips, error) = CaptureIps.Descubrir(new CaptureOptions { Mode = "explicit", AllowLoopback = false }, new TablaFalsa(), new[] { "10.0.0.5" });
        Assert.Empty(ips);
        Assert.NotNull(error);
        var (ips2, _) = CaptureIps.Descubrir(new CaptureOptions { Mode = "explicit", Interfaces = { "10.0.0.5" } }, new TablaFalsa(), Array.Empty<string>());
        Assert.Equal(new[] { "10.0.0.5", "127.0.0.1" }, ips2);
    }

    [Fact]
    public void CaptureIps_Auto_UneEquipoExtraYTablaSinLinkLocal()
    {
        var t = new TablaFalsa();
        t.Filas.Add(new FilaTcp(2, "172.23.1.1", 80, "0.0.0.0", 0, 1));
        t.Filas.Add(new FilaTcp(2, "169.254.3.3", 80, "0.0.0.0", 0, 1));
        t.Filas.Add(new FilaTcp(2, "0.0.0.0", 81, "0.0.0.0", 0, 1));
        var (ips, error) = CaptureIps.Descubrir(new CaptureOptions { ExtraInterfaces = { "10.9.9.9" } }, t, new[] { "10.0.0.5" });
        Assert.Null(error);
        Assert.Equal(new[] { "10.0.0.5", "10.9.9.9", "127.0.0.1", "172.23.1.1" }, ips);
    }

    // ------------------------------------------------------------------ pruebas reales (Administrador)
    [Fact]
    [Trait("Real", "admin")]
    public void Real_TablaTcp_VeElEscuchaDeEsteProceso_YSuNombreDeEjecutable()
    {
        var puerto = PuertosLibres.Obtener();
        using var oyente = new TcpListener(IPAddress.Loopback, puerto);
        oyente.Start();
        var ip = new IpHelper();
        var yo = Environment.ProcessId;
        var fila = ip.LeerTabla().Single(f => f.Estado == 2 && f.PuertoLocal == puerto);
        Assert.Equal(yo, fila.Pid);
        Assert.Equal("127.0.0.1", fila.IpLocal);
        Assert.Contains(puerto, ip.PuertosEnEscucha()!);
        Assert.Equal(Path.GetFileName(Environment.ProcessPath), ip.NombreEjecutable(yo));
    }

    [Fact]
    [Trait("Real", "admin")]
    public void Real_ProcessApi_LeeEsteProcesoYElSistema()
    {
        var api = new ProcessApi();
        var yo = Environment.ProcessId;
        Assert.True(api.ListProcesses().ContainsKey(yo));
        var r = api.Read(yo);
        Assert.NotNull(r);
        Assert.True(r!.Ws > 0 && r.Priv > 0 && r.Handles > 0 && r.Cpu > 0 && r.Created > 0);
        var (idle, total) = api.SystemTimes();
        Assert.InRange(idle, 1, total);
        var (memTotal, memUsada) = api.Memory();
        Assert.InRange(memUsada, 1, memTotal);
        Assert.True(api.Ncpu >= 1);
    }

    private sealed class Grabador : IEventSink
    {
        private long _n;

        public List<Evento> Eventos { get; } = new();

        public long NewId() => Interlocked.Increment(ref _n);

        public void Publish(Evento evento)
        {
            lock (Eventos)
            {
                Eventos.Add(evento.Clonar());
            }
        }

        public void Broadcast(string tipo, object? carga)
        {
        }

        public List<Evento> Copia()
        {
            lock (Eventos)
            {
                return Eventos.ToList();
            }
        }
    }

    [Fact]
    public void ContadoresSinAbrirElProceso_CoincidenConLosDeOpenProcess()
    {
        // Es lo que usa el detector cuando corre sin Administrador (LOCAL SERVICE) y no puede abrir los procesos de otras cuentas.
        var api = new ProcessApi();
        var pid = Environment.ProcessId;
        var abierto = api.Read(pid)!;
        var snap = api.ReadSinAbrir(pid)!;
        Assert.NotNull(snap);
        Assert.Equal(abierto.Created, snap.Created);                                  // misma hora de creación (FILETIME)
        Assert.InRange(snap.Ws, abierto.Ws * 0.5, abierto.Ws * 1.5);
        Assert.InRange(snap.Priv, abierto.Priv * 0.5, abierto.Priv * 1.5);
        Assert.InRange(snap.Handles, abierto.Handles - 100, abierto.Handles + 100);
        Assert.InRange(snap.Cpu, abierto.Cpu - 20_000_000, abierto.Cpu + 20_000_000);  // ±2 s de CPU entre las dos lecturas
        Assert.True(snap.IoRead > 0 && snap.IoWrite >= 0);
        Assert.Null(api.ReadSinAbrir(int.MaxValue - 1));
    }

    [Fact]
    [Trait("Real", "admin")]
    public async Task Real_Captura_LoopbackPropio_Produce3EventosHttpConElProcesoDeEstaPrueba()
    {
        await using var servidor = new ReceptorIngest();                 // servidor HTTP loopback propio, puerto 18900+
        var tabla = new IpHelper();
        var opciones = new FlowEngineOptions();
        opciones.Services["prueba"] = new ServicioCatalogo { Ports = { servidor.Puerto }, Proto = "http" };
        var procs = new ProcMap(new Dictionary<int, string> { [servidor.Puerto] = "prueba" }, tabla);
        var sink = new Grabador();
        var motor = new FlowEngine(opciones, sink, procs);
        motor.FijarIpsLocales(new[] { "127.0.0.1" });
        using var fuente = new RawSocketSource(new[] { "127.0.0.1" });
        using var anfitrion = new CaptureHost(motor, fuente, procs);
        anfitrion.Iniciar();
        Assert.Equal(new[] { "127.0.0.1" }, motor.Sockets);

        using var http = new HttpClient();
        for (var i = 0; i < 3; i++)
        {
            var r = await http.PostAsync(servidor.Url, new StringContent("{\"n\":" + i + "}", System.Text.Encoding.UTF8, "application/json"));
            r.EnsureSuccessStatusCode();
        }
        var limite = DateTime.UtcNow.AddSeconds(15);
        while (sink.Copia().Count(e => e is { Kind: "http", State: "done" }) < 3 && DateTime.UtcNow < limite)
        {
            await Task.Delay(100);
        }
        anfitrion.Detener();

        var http3 = sink.Copia().Where(e => e is { Kind: "http", State: "done" })
            .GroupBy(e => e.Entero("id")).Select(g => g.Last()).ToList();
        Assert.Equal(3, http3.Count);
        Assert.All(http3, e =>
        {
            Assert.Equal("POST", e.Method);
            Assert.Equal("/api/ingest", e.Url);
            Assert.Equal(200, e.Entero("status"));
            Assert.Equal("prueba", e.Service);
            // el proceso dueño del socket cliente es ESTE (que además escucha en el puerto del servicio, así que sale su etiqueta)
            Assert.Equal("prueba", e.Texto("src_proc"));
            Assert.False(e.Booleano("src_remote"));
        });
        Assert.Equal(0, anfitrion.Descartados);
    }

    [Fact]
    [Trait("Real", "admin")]
    public async Task Real_Muestreador_DevuelveCpuYMemoriaDelProcesoQueEscucha()
    {
        await using var servidor = new ReceptorIngest();
        var tabla = new IpHelper();
        var servicios = new Dictionary<string, ServicioCatalogo> { ["prueba"] = new() { Ports = { servidor.Puerto }, Proto = "http" } };
        var procs = new ProcMap(new Dictionary<int, string> { [servidor.Puerto] = "prueba" }, tabla);
        var sampler = new Sampler(new Grabador(), servicios, procs, new ContadoresFijos(), new ProcessApi());
        sampler.Muestrear();
        var t = Stopwatch.StartNew();
        while (t.ElapsedMilliseconds < 400)
        {
            _ = Math.Sqrt(t.ElapsedTicks);       // algo de CPU
        }
        var m = sampler.Muestrear();
        var s = m.Svc["prueba"];
        Assert.Contains((long)Environment.ProcessId, s.Pids);
        Assert.True(s.Ws > 0 && s.Priv > 0 && s.Thr > 0 && s.Hnd > 0 && s.N >= 1 && s.Up >= 0);
        Assert.InRange(m.Sys.Cpu, 0, 100.0001);
        Assert.True(m.Sys.MemTotal > 0);
    }

    private sealed class ContadoresFijos : IServiceCounters
    {
        public (long BytesIn, long BytesOut, long Responses) Get(string servicio) => (0, 0, 0);
    }
}
