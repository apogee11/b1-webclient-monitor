using System.Net;
using System.Text.Json.Nodes;
using B1Monitor.Common.Enroll;
using B1Monitor.Interop.Tests.Support;

namespace B1Monitor.Interop.Tests;

/// <summary>
/// (i) Detector .NET -> backend .NET (EXE publicado, HTTPS autofirmado) con ALTA POR CADENA DE CONEXIÓN: <c>cadena</c> genera el
/// código, <see cref="EnrollClient"/> lo canjea con pinning de huella, y el detector (DetectorHost reproduciendo un escenario
/// golden) empuja por HTTPS fijando esa huella.
/// </summary>
public sealed class AltaPorCadenaTests : IDisposable
{
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "b1mon_alta_" + Guid.NewGuid().ToString("N")[..8]);

    public AltaPorCadenaTests() => Directory.CreateDirectory(_tmp);

    public void Dispose()
    {
        for (var i = 0; i < 10; i++)
        {
            try
            {
                Directory.Delete(_tmp, true);
                return;
            }
            catch (IOException)
            {
                Thread.Sleep(300);
            }
        }
    }

    [FactBackendExe]
    public async Task AltaPorCadena_ElDetectorEmpujaPorHttpsYElBackendRecibeTodo()
    {
        using var backend = new BackendExe(http: false);
        var cadena = backend.NuevaCadena("interop");
        backend.Iniciar();

        // la versión del backend informa de la misma huella que la cadena
        var version = await backend.GetJsonAsync("/api/version");
        Assert.Equal(cadena.Huella, version!["tls"]!["fingerprint_sha256"]!.GetValue<string>());

        using var cliente = new EnrollClient(cadena);
        await cliente.ComprobarAsync();
        var alta = await cliente.CanjearAsync("det-alta", DetectorEscenario.Version);
        Assert.Equal("det-alta", alta.Name);
        Assert.StartsWith("https://127.0.0.1:", alta.IngestUrl);
        Assert.EndsWith("/api/ingest", alta.IngestUrl);

        // el código es de un solo uso
        var segundo = await Assert.ThrowsAsync<EnrollException>(() => cliente.CanjearAsync("det-otro", "1"));
        Assert.Equal(TipoErrorAlta.CodigoInvalido, segundo.Tipo);

        await using var detector = await DetectorEscenario.IniciarAsync("interleaved", Path.Combine(_tmp, "det"), alta.Name, alta.Token,
            alta.IngestUrl, cadena.Huella, permitirHttp: false);
        await Esperar.HastaAsync(() => Task.FromResult(detector.Replay.Terminado), "terminó la reproducción de paquetes");

        // eventos locales del detector == eventos del backend (misma multiconjunto de peticiones)
        List<JsonObject> locales = [];
        await Esperar.HastaAsync(async () =>
        {
            locales = await detector.EventosLocalesAsync();
            return locales.Count > 0 && Firmas(locales).SequenceEqual(Firmas(await EventosBackend(backend)));
        }, "el backend recibió todos los eventos del detector", 30);
        var remotos = await EventosBackend(backend);
        Assert.Equal(Firmas(locales), Firmas(remotos));

        var ahora = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var serie = await backend.GetJsonAsync($"/api/series?from={ahora - 600}&to={ahora + 600}&res=60");
        Assert.Equal(locales.Count, SumaPeticiones(serie!));

        // /api/detectors: up, origen «bd» (alta por cadena) y versión que mandó el detector
        await Esperar.HastaAsync(async () => (await Detector(backend, "det-alta"))?["up"]?.GetValue<bool>() == true, "detector up");
        var d = (await Detector(backend, "det-alta"))!;
        Assert.Equal("bd", d["origin"]!.GetValue<string>());
        Assert.Equal(DetectorEscenario.Version, d["version"]!.GetValue<string>());

        await Esperar.HastaAsync(async () =>
            (await backend.GetJsonAsync($"/api/resources/chart?from={ahora - 600}&to={ahora + 600}"))?["detectors"]?.AsArray()
                .Any(x => x?["t"]?.AsArray().Count > 0) == true, "llegaron los recursos");
        await Esperar.HastaAsync(async () =>
            (await backend.GetJsonAsync($"/api/availability?from={ahora - 600}&to={ahora + 600}"))?["detectors"]?.AsArray()
                .Any(x => x?.GetValue<string>() == "det-alta") == true, "llegó la disponibilidad");
    }

    [FactBackendExe]
    public async Task ConHuellaDistinta_ElDetectorNoEntregaNada_YElAltaNoQuemaElCodigo()
    {
        using var backend = new BackendExe(http: false);
        var cadena = backend.NuevaCadena();
        backend.Iniciar();

        var falsa = (cadena.Huella[0] == 'a' ? "b" : "a") + cadena.Huella[1..];
        using (var malo = new EnrollClient(cadena with { Huella = falsa }))
        {
            var ex = await Assert.ThrowsAsync<EnrollException>(() => malo.CanjearAsync("det-x", "1"));
            Assert.Equal(TipoErrorAlta.HuellaNoCoincide, ex.Tipo);
        }

        // el código no llegó a enviarse: con la huella buena sigue sirviendo
        using var bueno = new EnrollClient(cadena);
        var alta = await bueno.CanjearAsync("det-huella", DetectorEscenario.Version);

        await using var detector = await DetectorEscenario.IniciarAsync("http_keepalive", Path.Combine(_tmp, "det"), alta.Name, alta.Token,
            alta.IngestUrl, falsa, permitirHttp: false);
        await Esperar.HastaAsync(() => Task.FromResult(detector.Replay.Terminado), "terminó la reproducción de paquetes");
        Assert.True((await detector.EventosLocalesAsync()).Count > 0, "el detector sí captura eventos");
        await Task.Delay(4000);   // varios ciclos de empuje (cada 0,3 s) con backoff

        Assert.Empty(await EventosBackend(backend));
        var d = await Detector(backend, "det-huella");
        Assert.True(d is null || d["up"]?.GetValue<bool>() != true, "el backend no debe ver vivo al detector que no logra validar el certificado");
        Assert.Null(d?["last_seen"]?.GetValue<double?>());
    }

    [FactBackendExe]
    public async Task TrasRevocarElDetector_DejaDeAceptarse()
    {
        using var backend = new BackendExe(http: false);
        var cadena = backend.NuevaCadena();
        backend.Iniciar();
        using var cliente = new EnrollClient(cadena);
        var alta = await cliente.CanjearAsync("det-revoca", DetectorEscenario.Version);

        await using var detector = await DetectorEscenario.IniciarAsync("http_keepalive", Path.Combine(_tmp, "det"), alta.Name, alta.Token,
            alta.IngestUrl, cadena.Huella, permitirHttp: false);
        await Esperar.HastaAsync(async () => (await EventosBackend(backend)).Count > 0, "el backend recibe eventos antes de revocar");
        Assert.Equal(HttpStatusCode.OK, (await Ingest(backend, alta.Token)).StatusCode);

        using (var r = await backend.EnviarAsync(HttpMethod.Delete, "/api/detectors/det-revoca"))
        {
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await Ingest(backend, alta.Token)).StatusCode);
        var antes = (await EventosBackend(backend)).Count;
        await Task.Delay(1500);
        Assert.Equal(antes, (await EventosBackend(backend)).Count);
    }

    private static async Task<HttpResponseMessage> Ingest(BackendExe backend, string token)
    {
        using var m = new HttpRequestMessage(HttpMethod.Post, "/api/ingest")
        {
            Content = new ByteArrayContent("{\"events\":[],\"res\":[],\"services\":{},\"avail\":null}"u8.ToArray()),
        };
        m.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        m.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        m.Headers.TryAddWithoutValidation("X-Monitor-Contract", B1Monitor.Contracts.ContratoVersion.Actual.ToString());
        return await backend.Cliente.SendAsync(m);
    }

    internal static async Task<JsonNode?> Detector(BackendExe backend, string nombre) =>
        (await backend.GetJsonAsync("/api/detectors"))!["detectors"]!.AsArray().FirstOrDefault(x => x?["name"]?.GetValue<string>() == nombre);

    internal static async Task<List<JsonObject>> EventosBackend(BackendExe backend)
    {
        var ahora = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var j = (await backend.GetJsonAsync($"/api/events/window?ts={ahora - 600}&to_ts={ahora + 600}&limit=500&dir=fwd&total=1"))!;
        return DetectorEscenario.Filas(j["schema"]!.AsArray(), j["items"]!.AsArray());
    }

    /// <summary>Multiconjunto ordenado de (clase, método, url, estado, código) para comparar sin ids ni tiempos.</summary>
    internal static List<string> Firmas(IEnumerable<JsonObject> filas) => filas
        .Select(e => string.Join('|', new[] { "kind", "service", "method", "url", "status", "state" }.Select(k => e[k]?.ToJsonString() ?? "null")))
        .OrderBy(s => s, StringComparer.Ordinal).ToList();

    private static long SumaPeticiones(JsonNode serie)
    {
        var t = serie["totals"];
        if (t is JsonObject o)
        {
            return o.Where(kv => kv.Key == "all").Select(kv => kv.Value!.GetValue<long>()).FirstOrDefault();
        }
        return -1;
    }
}
