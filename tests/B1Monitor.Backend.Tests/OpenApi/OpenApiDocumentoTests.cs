using System.Text.Json;
using System.Text.RegularExpressions;
using B1Monitor.Backend.Core.OpenApi;
using Microsoft.OpenApi;

namespace B1Monitor.Backend.Tests.OpenApiDoc;

public sealed class OpenApiDocumentoTests
{
    /// <summary>
    /// Rutas que el router sirve. AL AÑADIR O QUITAR UNA RUTA EN BackendApp.Router.cs / BackendApp.Enroll.cs HAY QUE
    /// ACTUALIZAR ESTA LISTA Y <c>OpenApiDocumento</c> (el test fallará si no coinciden).
    /// </summary>
    public static readonly string[] RutasServidas =
    [
        "/api/stream", "/api/stream/full", "/api/status", "/api/detectors", "/api/detectors/{name}", "/api/settings", "/api/alerts", "/api/alerts/recipients", "/api/alerts/smtp",
        "/api/series", "/api/events/window", "/api/resources/at", "/api/resources/range", "/api/resources/chart",
        "/api/availability", "/api/event/{id}", "/api/export", "/api/events", "/api/timeline", "/api/config",
        "/api/sessions", "/api/history/clear", "/api/clear", "/api/ingest", "/api/enroll", "/api/enroll/check",
        "/api/enroll/codes", "/api/version", "/api/docs", "/api/docs/openapi.json", "/api/docs/assets/{fichero}",
    ];

    private static JsonElement Doc() => JsonDocument.Parse(OpenApiDocumento.Json()).RootElement;

    [Fact]
    public void ParseaComoOpenApiValidoSinErrores()
    {
        var r = OpenApiDocument.Parse(OpenApiDocumento.Json(), "json");
        Assert.NotNull(r.Document);
        Assert.Empty(r.Diagnostic?.Errors ?? []);
        Assert.Equal("Seidor B1 Web Client Monitor – Central server", r.Document!.Info.Title);
        Assert.Equal("3.0.3", Doc().GetProperty("openapi").GetString());
    }

    [Fact]
    public void ContieneTodasLasRutasServidas()
    {
        var paths = Doc().GetProperty("paths");
        foreach (var ruta in RutasServidas)
        {
            Assert.True(paths.TryGetProperty(ruta, out _), "Missing in OpenAPI: " + ruta);
        }
        Assert.Equal(RutasServidas.Length, paths.EnumerateObject().Count());
    }

    [Fact]
    public void LasRutasDelCodigoFuenteEstanDocumentadas()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !Directory.Exists(Path.Combine(dir, "src", "B1Monitor.Backend.Core", "Http")))
        {
            dir = Path.GetDirectoryName(dir);
        }
        if (dir is null)
        {
            return; // sin código fuente (ejecución fuera del repo): lo cubre la lista fija
        }
        var paths = Doc().GetProperty("paths");
        var literales = new HashSet<string>();
        foreach (var f in Directory.GetFiles(Path.Combine(dir, "src", "B1Monitor.Backend.Core", "Http"), "BackendApp.*.cs"))
        {
            foreach (Match m in Regex.Matches(File.ReadAllText(f), "\"(/api/[a-z0-9/_-]+?)/?\""))
            {
                literales.Add(m.Groups[1].Value);
            }
        }
        foreach (var l in literales)
        {
            var cubierto = paths.EnumerateObject().Any(p => p.Name == l || p.Name.StartsWith(l + "/", StringComparison.Ordinal));
            Assert.True(cubierto, "Ruta del router sin documentar: " + l);
        }
    }

    [Fact]
    public void IngestYEnrollDocumentanSusErrores()
    {
        var paths = Doc().GetProperty("paths");
        foreach (var (ruta, codigos) in new (string, string[])[]
                 {
                     ("/api/ingest", ["200", "400", "401", "500"]),
                     ("/api/enroll", ["200", "401", "409", "429", "500"]),
                     ("/api/enroll/check", ["200", "401", "429"]),
                     ("/api/enroll/codes", ["200", "403"]),
                     ("/api/detectors/{name}", ["200", "403", "404"]),
                 })
        {
            var op = paths.GetProperty(ruta);
            var o = op.EnumerateObject().First(x => x.Name is "post" or "delete").Value;
            foreach (var c in codigos)
            {
                Assert.True(o.GetProperty("responses").TryGetProperty(c, out var resp), $"{ruta} sin {c}");
                if (c != "200")
                {
                    Assert.Equal("#/components/schemas/Error", resp.GetProperty("content").GetProperty("application/json")
                        .GetProperty("schema").GetProperty("$ref").GetString());
                }
            }
        }
        var r429 = paths.GetProperty("/api/enroll").GetProperty("post").GetProperty("responses").GetProperty("429");
        Assert.True(r429.GetProperty("headers").TryGetProperty("Retry-After", out _));
    }

    [Fact]
    public void TieneEsquemaBearerYCabeceraDeContrato()
    {
        var comp = Doc().GetProperty("components");
        var bearer = comp.GetProperty("securitySchemes").GetProperty("detectorBearer");
        Assert.Equal("http", bearer.GetProperty("type").GetString());
        Assert.Equal("bearer", bearer.GetProperty("scheme").GetString());
        var ingest = Doc().GetProperty("paths").GetProperty("/api/ingest").GetProperty("post");
        Assert.Equal("detectorBearer", ingest.GetProperty("security")[0].EnumerateObject().First().Name);
        Assert.Contains(ingest.GetProperty("parameters").EnumerateArray(), p => p.GetProperty("name").GetString() == "X-Monitor-Contract");
        foreach (var e in new[] { "Error", "EventoResumen", "IngestRequest", "IngestResponse", "EnrollRequest", "EnrollResponse", "DetectorSalud", "VersionRespuesta", "Ajustes", "MuestraRecursos" })
        {
            Assert.True(comp.GetProperty("schemas").TryGetProperty(e, out _), "Falta el esquema " + e);
        }
        var props = comp.GetProperty("schemas").GetProperty("EventoResumen").GetProperty("properties");
        Assert.True(props.TryGetProperty("trace", out _) && props.TryGetProperty("src_proc", out _));
    }
}
