using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;
using B1Monitor.Contracts;
using B1Monitor.Detector.Core;
using B1Monitor.Detector.Core.Capture;
using B1Monitor.Detector.Core.Config;
using B1Monitor.Detector.Tests.Support;

namespace B1Monitor.Detector.Tests;

/// <summary>A14: el anfitrión ensambla y para limpiamente todas las piezas del detector con una fuente de paquetes falsa o de reproducción.</summary>
public sealed class DetectorHostTests : IDisposable
{
    private const string Token = "test-token-0001";
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "b1mon_host_" + Guid.NewGuid().ToString("N")[..8]);

    public DetectorHostTests() => Directory.CreateDirectory(_tmp);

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

    private DetectorConfig Config(int puerto)
    {
        var logs = Path.Combine(_tmp, "logs");
        Directory.CreateDirectory(logs);
        return new DetectorConfig
        {
            Name = "det-prueba",
            ListenPort = puerto,
            Token = Token,
            WebclientLogs = logs,
            StorePath = Path.Combine(_tmp, "d.sqlite"),
            Capture = { Sniffer = true },                               // estos tests usan la fuente de paquetes falsa
            Push = { BackendUrl = "" },                                 // sin push: solo la API local
            Services = { ["tcli"] = new ServicioCatalogo { Ports = { 9902 }, Proto = "http" } },
        };
    }

    private static HttpClient Cliente(int puerto, bool conToken = true)
    {
        var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{puerto}") };
        if (conToken)
        {
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        }
        return http;
    }

    private static void AssertPuertoLibre(int puerto)
    {
        var l = new TcpListener(IPAddress.Loopback, puerto);
        l.Start();
        l.Stop();
    }

    [Fact]
    public async Task ConFuenteFalsa_Health_Responde_YLaParadaDejaTodoLibre()
    {
        var puerto = PuertosLibres.Obtener();
        var cfg = Config(puerto);
        var fuente = new FuenteFalsa();
        var host = new DetectorHost(cfg, SistemaFalso.Dependencias(fuente), new DetectorHostOpciones { CarpetaDatos = _tmp, Version = "9.9.9" });
        await host.IniciarAsync();
        Assert.Equal(puerto, host.PuertoApi);
        Assert.Equal(new[] { "falsa" }, host.Interfaces);
        Assert.True(fuente.Iniciada);

        using (var http = Cliente(puerto, conToken: false))
        {
            var salud = await http.GetAsync("/api/health");
            Assert.Equal(HttpStatusCode.OK, salud.StatusCode);
            Assert.Contains("\"ok\":true", await salud.Content.ReadAsStringAsync());
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/api/status")).StatusCode);
        }
        using (var http = Cliente(puerto))
        {
            var estado = JsonDocument.Parse(await http.GetStringAsync("/api/status")).RootElement;
            Assert.Equal(JsonValueKind.Object, estado.GetProperty("push").ValueKind);
            Assert.False(estado.GetProperty("push").GetProperty("enabled").GetBoolean());
            Assert.Contains("tcli", await http.GetStringAsync("/api/config"));
        }

        await host.DetenerAsync();
        Assert.True(fuente.Detenida && fuente.Liberada);
        AssertPuertoLibre(puerto);
        File.Delete(cfg.StorePath);                                       // la BD ya no está bloqueada
        Assert.False(File.Exists(cfg.StorePath));
        await host.DetenerAsync();                                        // idempotente
    }

    [Fact]
    public async Task OpcionesDeEjecucion_PrevalecenSobreElConfig()
    {
        var puertoConfig = PuertosLibres.Obtener();
        var puertoReal = PuertosLibres.Obtener();
        var cfg = Config(puertoConfig);
        var guardado = Path.Combine(_tmp, "guardado");
        await using var host = new DetectorHost(cfg, SistemaFalso.Dependencias(new FuenteFalsa()),
            new DetectorHostOpciones { Host = "127.0.0.1", Puerto = puertoReal, Guardar = guardado, CarpetaDatos = _tmp });
        await host.IniciarAsync();
        Assert.Equal(puertoReal, host.PuertoApi);
        using var http = Cliente(puertoReal, conToken: false);
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/api/health")).StatusCode);
        AssertPuertoLibre(puertoConfig);
    }

    [Fact]
    public async Task ConReplay_LosEventosLlegaranALaApiYALaBd()
    {
        var puerto = PuertosLibres.Obtener();
        var cfg = Config(puerto);
        var meta = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(RepoPaths.Golden, "packets", "http_chunked.meta.json"))).RootElement;
        cfg.Services = JsonContrato.Leer<Dictionary<string, ServicioCatalogo>>(System.Text.Encoding.UTF8.GetBytes(meta.GetProperty("services").GetRawText()))!;
        var replay = new ReplayPacketSource(Path.Combine(RepoPaths.Golden, "packets", "http_chunked.packets.jsonl"));
        await using var host = new DetectorHost(cfg, SistemaFalso.Dependencias(replay), new DetectorHostOpciones { CarpetaDatos = _tmp });
        await host.IniciarAsync();

        using var http = Cliente(puerto);
        var limite = DateTime.UtcNow.AddSeconds(15);
        var total = 0;
        while (total == 0 && DateTime.UtcNow < limite)
        {
            await Task.Delay(150);
            total = JsonDocument.Parse(await http.GetStringAsync("/api/events?since=0")).RootElement.GetProperty("events").GetArrayLength();
        }
        Assert.True(total > 0, "la reproducción debería producir eventos visibles en /api/events");
        var estado = JsonDocument.Parse(await http.GetStringAsync("/api/status")).RootElement;
        Assert.True(estado.GetProperty("packets").GetInt64() > 0);
    }

    [Fact]
    public async Task SiLaApiNoPuedeArrancar_ElAnfitrionLiberaLoYaArrancado()
    {
        using var ocupado = new TcpListener(IPAddress.Loopback, PuertosLibres.Obtener());
        ocupado.Start();
        var cfg = Config(((IPEndPoint)ocupado.LocalEndpoint).Port);
        var fuente = new FuenteFalsa();
        var host = new DetectorHost(cfg, SistemaFalso.Dependencias(fuente), new DetectorHostOpciones { CarpetaDatos = _tmp });
        await Assert.ThrowsAnyAsync<Exception>(host.IniciarAsync);
        Assert.True(fuente.Detenida && fuente.Liberada);
        File.Delete(cfg.StorePath);
        Assert.False(File.Exists(cfg.StorePath));
    }

    [Fact]
    public async Task PushHttpSinPermiso_FallaAlArrancarYLimpia()
    {
        var cfg = Config(PuertosLibres.Obtener());
        cfg.Push.BackendUrl = "http://127.0.0.1:18999/api/ingest";        // allow_insecure_http no activado
        var fuente = new FuenteFalsa();
        var host = new DetectorHost(cfg, SistemaFalso.Dependencias(fuente), new DetectorHostOpciones { CarpetaDatos = _tmp });
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(host.IniciarAsync);
        Assert.Contains("allow_insecure_http", ex.Message);
        Assert.True(fuente.Liberada);
        AssertPuertoLibre(cfg.ListenPort);
    }

    [Fact]
    public async Task HostNoLoopback_AvisaEnElArranque()
    {
        var avisos = new List<string>();
        var cfg = Config(PuertosLibres.Obtener());
        cfg.ListenHost = "0.0.0.0";
        await using var host = new DetectorHost(cfg, SistemaFalso.Dependencias(new FuenteFalsa(), avisos.Add), new DetectorHostOpciones { CarpetaDatos = _tmp });
        await host.IniciarAsync();
        Assert.Contains(avisos, a => a.StartsWith("WARNING: listening on 0.0.0.0", StringComparison.Ordinal));
        Assert.DoesNotContain(avisos, a => a.Contains(Token, StringComparison.Ordinal));
    }

    [Fact]
    public void Argumentos_Run_SeAnalizanYSeRechazanLosInvalidos()
    {
        var (a, error) = ArgumentosRun.Analizar(new[] { "--config", "c.json", "--host", "127.0.0.1", "--port", "18950", "--save" });
        Assert.Null(error);
        Assert.Equal("c.json", a!.Config);
        Assert.Equal("127.0.0.1", a.Host);
        Assert.Equal(18950, a.Puerto);
        Assert.Equal("", a.Guardar);
        Assert.Equal("d", ArgumentosRun.Analizar(new[] { "--save", "d", "--port", "1" }).Argumentos!.Guardar);
        Assert.Null(ArgumentosRun.Analizar(Array.Empty<string>()).Argumentos!.Guardar);
        foreach (var malo in new[] { new[] { "--port", "x" }, new[] { "--port", "70000" }, new[] { "--config" }, new[] { "--nada" } })
        {
            Assert.NotNull(ArgumentosRun.Analizar(malo).Error);
        }
    }
}
