using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using B1Monitor.Backend.Core.Http;

namespace B1Monitor.Backend.Tests.OpenApiDoc;

/// <summary>Backend en proceso para las pruebas de /api/docs. Puertos 18800-18899 (propios de este paquete).</summary>
public sealed class DocsFixture : IDisposable
{
    private static int _siguiente = 18800;
    private static readonly object Cerrojo = new();
    private readonly string _carpeta = Path.Combine(Path.GetTempPath(), "b1m_docs_" + Guid.NewGuid().ToString("N")[..10]);

    public DocsFixture()
    {
        Directory.CreateDirectory(_carpeta);
        var topo = Path.Combine(_carpeta, "topology.json");
        File.WriteAllText(topo, "[]");
        App = new BackendApp(new BackendOptions
        {
            StorePath = Path.Combine(_carpeta, "t.sqlite"),
            SettingsPath = Path.Combine(_carpeta, "rs.json"),
            TopologyPath = topo,
            ListenPort = Obtener(),
        });
        App.Iniciar().GetAwaiter().GetResult();
        Http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{App.Puerto}"), Timeout = TimeSpan.FromSeconds(30) };
    }

    public BackendApp App { get; }
    public HttpClient Http { get; }

    private static int Obtener()
    {
        lock (Cerrojo)
        {
            for (var i = 0; i < 100; i++)
            {
                var p = _siguiente++;
                if (_siguiente > 18899)
                {
                    _siguiente = 18800;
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
        throw new InvalidOperationException("Sin puertos libres en 18800-18899.");
    }

    public void Dispose()
    {
        Http.Dispose();
        App.Dispose();
        try
        {
            Directory.Delete(_carpeta, true);
        }
        catch (IOException)
        {
            // SQLite puede tardar en soltar el fichero
        }
    }
}

public sealed class OpenApiHttpTests : IClassFixture<DocsFixture>
{
    private readonly DocsFixture _f;

    public OpenApiHttpTests(DocsFixture f) => _f = f;

    [Fact]
    public async Task DocsDevuelveHtmlSinEnlacesExternos()
    {
        var r = await _f.Http.GetAsync("/api/docs");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.StartsWith("text/html", r.Content.Headers.ContentType!.ToString());
        var html = await r.Content.ReadAsStringAsync();
        Assert.DoesNotContain("http://", html);
        Assert.DoesNotContain("https://", html);
        Assert.Contains("/api/docs/assets/swagger-ui-bundle.js", html);
        foreach (Match m in Regex.Matches(html, "(?:src|href)=\"([^\"]+)\""))
        {
            Assert.StartsWith("/api/docs/assets/", m.Groups[1].Value);
        }
    }

    [Fact]
    public async Task OpenApiJsonEsJson()
    {
        var r = await _f.Http.GetAsync("/api/docs/openapi.json");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.StartsWith("application/json", r.Content.Headers.ContentType!.ToString());
        using var d = System.Text.Json.JsonDocument.Parse(await r.Content.ReadAsStringAsync());
        Assert.True(d.RootElement.GetProperty("paths").TryGetProperty("/api/docs", out _));
    }

    [Theory]
    [InlineData("swagger-ui-bundle.js", "application/javascript")]
    [InlineData("swagger-ui.css", "text/css")]
    [InlineData("swagger-init.js", "application/javascript")]
    public async Task AssetsSeSirvenConSuTipo(string nombre, string tipo)
    {
        var r = await _f.Http.GetAsync("/api/docs/assets/" + nombre);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.StartsWith(tipo, r.Content.Headers.ContentType!.ToString());
        Assert.True((await r.Content.ReadAsByteArrayAsync()).Length > 100);
    }

    [Theory]
    [InlineData("nope.js")]
    [InlineData("..%2Fsettings")]
    [InlineData("%2e%2e/x")]
    [InlineData("swagger-ui.css.map")]
    [InlineData("")]
    public async Task NombreNoPermitidoDa404(string nombre)
    {
        var r = await _f.Http.GetAsync("/api/docs/assets/" + nombre);
        Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
    }

    [Theory]
    [InlineData("../openapi.json")]
    [InlineData("..\\x")]
    [InlineData("sub/swagger-ui.css")]
    public void ListaBlancaRechazaRutasLibres(string nombre)
    {
        // HttpClient normaliza «..» antes de enviar, así que se comprueba la lista blanca directamente
        Assert.False(B1Monitor.Backend.Core.OpenApi.OpenApiVisor.TryAsset(nombre, out _, out _));
    }

    [Fact]
    public async Task RutaDocsDesconocidaDa404()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await _f.Http.GetAsync("/api/docs/otra")).StatusCode);
    }
}
