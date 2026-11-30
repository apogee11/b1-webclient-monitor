using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using B1Monitor.Backend.Core.Http;
using B1Monitor.Backend.Core.Tls;
using B1Monitor.Common.Conexion;
using B1Monitor.Common.Enroll;
using B1Monitor.Common.Tls;

namespace B1Monitor.Backend.Tests.Altas;

/// <summary>B12: altas por HTTPS con pinning contra el backend real en proceso (cliente = el de la Fase A, A18).</summary>
public sealed class AltasHttpTests : IAsyncLifetime
{
    private static int _siguiente = 18970;
    private static readonly object Cerrojo = new();

    private string _carpeta = "";
    private BackendApp _app = null!;
    private HttpClient _http = null!;
    private string _huella = "";
    private int _puerto;

    private static int Puerto()
    {
        lock (Cerrojo)
        {
            for (var i = 0; i < 30; i++)
            {
                var p = _siguiente++;
                if (_siguiente > 18999)
                {
                    _siguiente = 18970;
                }
                try
                {
                    using var l = new TcpListener(IPAddress.Loopback, p);
                    l.Start();
                    return p;
                }
                catch (SocketException)
                {
                    // ocupado
                }
            }
        }
        throw new InvalidOperationException("Sin puertos libres en 18970-18999.");
    }

    public async Task InitializeAsync()
    {
        _carpeta = Path.Combine(Path.GetTempPath(), "b1m_altas_" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(_carpeta);
        var topo = Path.Combine(_carpeta, "topology.json");
        File.WriteAllText(topo, """[{"name":"viejo","token":"test-token-viejo"}]""");
        var cert = new CertService().AsegurarCertificado(Path.Combine(_carpeta, "tls"), ["localhost"], ["127.0.0.1"], null);
        _huella = CertService.Huella(cert);
        _puerto = Puerto();
        _app = new BackendApp(new BackendOptions
        {
            StorePath = Path.Combine(_carpeta, "t.sqlite"),
            SettingsPath = Path.Combine(_carpeta, "rs.json"),
            TopologyPath = topo,
            ListenPort = _puerto,
            Certificado = cert,
            PublicHost = "127.0.0.1",
            RetardoFalloAltaMs = 0,
        });
        await _app.Iniciar();
        _http = Cliente();
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _app.DisposeAsync();
        try
        {
            Directory.Delete(_carpeta, true);
        }
        catch (IOException)
        {
            // temporal
        }
    }

    private HttpClient Cliente(string? huella = null) => new(new SocketsHttpHandler
    {
        UseProxy = false,
        SslOptions = { RemoteCertificateValidationCallback = ValidacionTls.CrearCallback(huella ?? _huella) },
    }) { BaseAddress = new Uri($"https://127.0.0.1:{_puerto}") };

    private async Task<(int Codigo, JsonElement Json, HttpResponseMessage Msg)> Enviar(HttpMethod m, string ruta, object? cuerpo, bool xMonitor = true, string? bearer = null)
    {
        var rq = new HttpRequestMessage(m, ruta);
        if (xMonitor)
        {
            rq.Headers.TryAddWithoutValidation("X-Monitor", "1");
        }
        if (bearer is not null)
        {
            rq.Headers.TryAddWithoutValidation("Authorization", "Bearer " + bearer);
        }
        if (cuerpo is not null)
        {
            rq.Content = new StringContent(cuerpo as string ?? JsonSerializer.Serialize(cuerpo), Encoding.UTF8, "application/json");
        }
        var r = await _http.SendAsync(rq);
        var texto = await r.Content.ReadAsStringAsync();
        return ((int)r.StatusCode, JsonDocument.Parse(texto.Length == 0 ? "{}" : texto).RootElement, r);
    }

    private async Task<CadenaConexion> NuevaCadena(bool reemplazar = false, int? ttl = null)
    {
        var r = await Enviar(HttpMethod.Post, "/api/enroll/codes", new { label = "pruebas", replace = reemplazar, ttl_seconds = ttl });
        Assert.Equal(200, r.Codigo);
        return CadenaConexion.Analizar(r.Json.GetProperty("connection_string").GetString());
    }

    private async Task<int> IngestarVacio(string token)
    {
        var r = await Enviar(HttpMethod.Post, "/api/ingest", """{"events":[],"res":[],"services":{}}""", false, token);
        return r.Codigo;
    }

    [Fact]
    public async Task ElFlujoCompletoDeAltaPorCadenaDeConexionFunciona()
    {
        var v = await Enviar(HttpMethod.Get, "/api/version", null, false);
        Assert.Equal(_huella, v.Json.GetProperty("tls").GetProperty("fingerprint_sha256").GetString());

        var cadena = await NuevaCadena();
        Assert.Equal(_huella, cadena.Huella);
        Assert.Equal(_puerto, cadena.Puerto);
        using var cliente = new EnrollClient(cadena);
        await cliente.ComprobarAsync();
        await cliente.ComprobarAsync(); // comprobar no consume
        var alta = await cliente.CanjearAsync("srv-nuevo", "1.0.0");
        Assert.Equal("srv-nuevo", alta.Name);
        Assert.Equal($"https://127.0.0.1:{_puerto}/api/ingest", alta.IngestUrl);

        Assert.Equal(200, await IngestarVacio(alta.Token));
        Assert.Equal(401, await IngestarVacio("otro-token"));
        Assert.Equal(200, await IngestarVacio("test-token-viejo")); // la topología heredada sigue valiendo

        var e = await Assert.ThrowsAsync<EnrollException>(() => cliente.CanjearAsync("srv-otro", "1.0.0"));
        Assert.Equal(TipoErrorAlta.CodigoInvalido, e.Tipo);

        var det = (await Enviar(HttpMethod.Get, "/api/detectors", null, false)).Json.GetProperty("detectors").EnumerateArray().ToList();
        Assert.Equal("bd", det.First(d => d.GetProperty("name").GetString() == "srv-nuevo").GetProperty("origin").GetString());
        Assert.Equal("topology", det.First(d => d.GetProperty("name").GetString() == "viejo").GetProperty("origin").GetString());
    }

    [Fact]
    public async Task InvalidoCaducadoYUsadoDanLaMismaRespuesta()
    {
        var usado = await NuevaCadena();
        using (var c = new EnrollClient(usado))
        {
            await c.CanjearAsync("a", "1");
        }
        var cuerpos = new List<string>();
        foreach (var codigo in new[] { "AAAA-BBBB-CCCC", usado.Codigo, "mal" })
        {
            var r = await Enviar(HttpMethod.Post, "/api/enroll", new { code = codigo, name = "x", version = "1" }, false);
            Assert.Equal(401, r.Codigo);
            cuerpos.Add(r.Json.GetRawText());
        }
        Assert.Single(cuerpos.Distinct());
    }

    [Fact]
    public async Task UnNombreEnUsoDa409SinQuemarElCodigoYUnCodigoDeReemplazoRotaElToken()
    {
        var c1 = await NuevaCadena();
        using var cl1 = new EnrollClient(c1);
        var alta1 = await cl1.CanjearAsync("srv", "1");
        var c2 = await NuevaCadena();
        using var cl2 = new EnrollClient(c2);
        var e = await Assert.ThrowsAsync<EnrollException>(() => cl2.CanjearAsync("srv", "1"));
        Assert.Equal(TipoErrorAlta.NombreEnUso, e.Tipo);
        await cl2.ComprobarAsync(); // sigue valiendo

        var c3 = await NuevaCadena(reemplazar: true);
        using var cl3 = new EnrollClient(c3);
        var alta3 = await cl3.CanjearAsync("srv", "1.1");
        Assert.Equal(401, await IngestarVacio(alta1.Token));
        Assert.Equal(200, await IngestarVacio(alta3.Token));
    }

    [Fact]
    public async Task TrasCincoFallosPorIpResponde429ConRetryAfter()
    {
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(401, (await Enviar(HttpMethod.Post, "/api/enroll/check", new { code = "AAAA-BBBB-CCC" + i }, false)).Codigo);
        }
        var r = await Enviar(HttpMethod.Post, "/api/enroll/check", new { code = "AAAA-BBBB-CCCC" }, false);
        Assert.Equal(429, r.Codigo);
        Assert.True(r.Msg.Headers.RetryAfter!.Delta!.Value.TotalSeconds is > 0 and <= 60);
        var buena = await NuevaCadena();
        var r2 = await Enviar(HttpMethod.Post, "/api/enroll", new { code = buena.Codigo, name = "z", version = "1" }, false);
        Assert.Equal(429, r2.Codigo); // bloqueada también para canjear
    }

    [Fact]
    public async Task LosCodigosSoloSeCreanDesdeLoopbackConXMonitor()
    {
        Assert.Equal(403, (await Enviar(HttpMethod.Post, "/api/enroll/codes", new { }, xMonitor: false)).Codigo);
        Assert.Equal(400, (await Enviar(HttpMethod.Post, "/api/enroll/codes", new { ttl_seconds = 30 })).Codigo);
        Assert.Equal(400, (await Enviar(HttpMethod.Post, "/api/enroll/codes", new { ttl_seconds = "x" })).Codigo);
        Assert.Equal(400, (await Enviar(HttpMethod.Post, "/api/enroll/codes", "no es json")).Codigo);
        var ok = await Enviar(HttpMethod.Post, "/api/enroll/codes", new { ttl_seconds = 600 });
        Assert.Equal(200, ok.Codigo);
        Assert.Matches("^[0-9A-Z]{4}-[0-9A-Z]{4}-[0-9A-Z]{4}$", ok.Json.GetProperty("code").GetString()!);
    }

    [Fact]
    public async Task RevocarQuitaElTokenYSoloDesdeLoopbackConXMonitor()
    {
        var cadena = await NuevaCadena();
        using var cl = new EnrollClient(cadena);
        var alta = await cl.CanjearAsync("srv-r", "1");
        Assert.Equal(403, (await Enviar(HttpMethod.Delete, "/api/detectors/srv-r", null, xMonitor: false)).Codigo);
        Assert.Equal(200, await IngestarVacio(alta.Token));
        Assert.Equal(200, (await Enviar(HttpMethod.Delete, "/api/detectors/srv-r", null)).Codigo);
        Assert.Equal(401, await IngestarVacio(alta.Token));
        Assert.Equal(404, (await Enviar(HttpMethod.Delete, "/api/detectors/srv-r", null)).Codigo);
        Assert.Equal(404, (await Enviar(HttpMethod.Delete, "/api/detectors/viejo", null)).Codigo); // de topology.json: no se revoca por API
    }

    [Fact]
    public async Task ElContratoSeVerificaYLaVersionDelDetectorSeMuestra()
    {
        var cadena = await NuevaCadena();
        using var cl = new EnrollClient(cadena);
        var alta = await cl.CanjearAsync("srv-v", "1.2.3");
        async Task<int> Con(string contrato)
        {
            var rq = new HttpRequestMessage(HttpMethod.Post, "/api/ingest") { Content = new StringContent("""{"events":[]}""", Encoding.UTF8, "application/json") };
            rq.Headers.TryAddWithoutValidation("Authorization", "Bearer " + alta.Token);
            rq.Headers.TryAddWithoutValidation("X-Monitor-Contract", contrato);
            rq.Headers.TryAddWithoutValidation("X-Detector-Version", "9.9.9");
            var r = await _http.SendAsync(rq);
            Assert.Equal("1", r.Headers.GetValues("X-Monitor-Contract").Single());
            return (int)r.StatusCode;
        }
        Assert.Equal(200, await Con("1"));
        Assert.Equal(200, await Con("0"));
        Assert.Equal(400, await Con("2"));
        Assert.Equal(400, await Con("x"));
        var det = (await Enviar(HttpMethod.Get, "/api/detectors", null, false)).Json.GetProperty("detectors").EnumerateArray()
            .First(d => d.GetProperty("name").GetString() == "srv-v");
        Assert.Equal("9.9.9", det.GetProperty("version").GetString());
    }

    [Fact]
    public async Task UnClienteConOtraHuellaNoLlegaAEnviarElCodigo()
    {
        var cadena = await NuevaCadena();
        var falsa = CadenaConexion.Crear("127.0.0.1", _puerto, new string('a', 64), cadena.Codigo);
        using var cl = new EnrollClient(falsa);
        var e = await Assert.ThrowsAsync<EnrollException>(() => cl.CanjearAsync("x", "1"));
        Assert.Equal(TipoErrorAlta.HuellaNoCoincide, e.Tipo);
        await new EnrollClient(cadena).ComprobarAsync(); // el código sigue intacto
    }

    [Fact]
    public async Task NombresInvalidosYCuerposRotosDan400()
    {
        var cadena = await NuevaCadena();
        foreach (var nombre in new[] { "", "con espacio", "../x", new string('a', 65) })
        {
            Assert.Equal(400, (await Enviar(HttpMethod.Post, "/api/enroll", new { code = cadena.Codigo, name = nombre, version = "1" }, false)).Codigo);
        }
        Assert.Equal(400, (await Enviar(HttpMethod.Post, "/api/enroll", "{roto", false)).Codigo);
        await new EnrollClient(cadena).ComprobarAsync();
    }

    [Fact]
    public async Task NiElCodigoNiElTokenAparecenEnLaAuditoria()
    {
        var cadena = await NuevaCadena();
        using var cl = new EnrollClient(cadena);
        var alta = await cl.CanjearAsync("srv-a", "1");
        var auditoria = string.Join("\n", _app.Altas.UltimaAuditoria().Select(a => $"{a.Evento}|{a.Detector}|{a.Ip}|{a.Detalle}"));
        Assert.Contains("alta|srv-a", auditoria, StringComparison.Ordinal);
        Assert.DoesNotContain(cadena.Codigo, auditoria, StringComparison.Ordinal);
        Assert.DoesNotContain(alta.Token, auditoria, StringComparison.Ordinal);
    }
}
