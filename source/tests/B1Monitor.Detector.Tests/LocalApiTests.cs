using System.Net.Http.Headers;
using System.Text.Json;
using B1Monitor.Contracts;
using B1Monitor.Detector.Core.Api;
using B1Monitor.Detector.Core.Store;
using B1Monitor.Detector.Tests.Support;

namespace B1Monitor.Detector.Tests;

/// <summary>A13: la API local .NET responde igual que api.py (golden de gen_detector_api.py) a una batería de 33 peticiones.</summary>
public sealed class LocalApiTests : IAsyncLifetime
{
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "b1mon_api_" + Guid.NewGuid().ToString("N")[..8]);
    private EventStore _es = null!;
    private LocalApi _api = null!;
    private JsonElement _golden;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_tmp);
        _golden = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(RepoPaths.Golden, "detector_api", "api.json"))).RootElement;
        var setup = _golden.GetProperty("setup");
        _es = new EventStore(Path.Combine(_tmp, "d.sqlite"));
        var store = new LocalStore(setup.GetProperty("ring").GetInt32(), 5_000_000, null, _es);
        foreach (var e in setup.GetProperty("events").EnumerateArray())
        {
            store.Publish(JsonContrato.Leer<Evento>(System.Text.Encoding.UTF8.GetBytes(e.GetRawText()))!);
        }
        foreach (var r in setup.GetProperty("res").EnumerateArray())
        {
            store.Broadcast("res", JsonContrato.Leer<MuestraRecursos>(System.Text.Encoding.UTF8.GetBytes(r.GetRawText())));
        }
        var servicios = JsonContrato.Leer<Dictionary<string, ServicioCatalogo>>(System.Text.Encoding.UTF8.GetBytes(setup.GetProperty("services").GetRawText()))!;
        var estadoMotor = (Dictionary<string, object?>)ValorJson.Convertir(setup.GetProperty("status"))!;
        var estadoPush = (Dictionary<string, object?>)ValorJson.Convertir(setup.GetProperty("push"))!;
        _api = new LocalApi(new LocalApiOptions { Port = PuertosLibres.Obtener(), Name = setup.GetProperty("name").GetString()!, Token = setup.GetProperty("token").GetString()! },
            store, servicios, () => new Dictionary<string, object?>(estadoMotor), () => new Dictionary<string, object?>(estadoPush));
        await _api.IniciarAsync();
    }

    public async Task DisposeAsync()
    {
        await _api.DisposeAsync();
        _es.Dispose();
        try
        {
            Directory.Delete(_tmp, true);
        }
        catch (IOException)
        {
            // temporal
        }
    }

    [Fact]
    public async Task Bateria_DeLaApiPython_DaLasMismasRespuestas()
    {
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{_api.Puerto}") };
        var n = 0;
        foreach (var r in _golden.GetProperty("requests").EnumerateArray())
        {
            var ruta = r.GetProperty("path").GetString()!;
            if (r.GetProperty("headers").TryGetProperty("Host", out var hv) && hv.GetString() == "")
            {
                continue;       // HttpClient no puede enviar «Host:» vacío: ese caso solo se comprueba en el Python
            }
            using var msg = new HttpRequestMessage(HttpMethod.Get, ruta);
            foreach (var h in r.GetProperty("headers").EnumerateObject())
            {
                if (h.Name == "Host")
                {
                    msg.Headers.Host = h.Value.GetString();
                }
                else
                {
                    msg.Headers.TryAddWithoutValidation(h.Name, h.Value.GetString());
                }
            }
            using var resp = await http.SendAsync(msg);
            var ctx = $"{ruta} (Host/Auth {r.GetProperty("headers").GetRawText()})";
            Assert.True((int)resp.StatusCode == r.GetProperty("status").GetInt32(), $"{ctx}: estado {(int)resp.StatusCode} en vez de {r.GetProperty("status").GetInt32()}");
            var cuerpo = JsonDocument.Parse(await resp.Content.ReadAsByteArrayAsync()).RootElement;
            Assert.True(ValorJson.Iguales(ValorJson.Convertir(r.GetProperty("body")), ValorJson.Convertir(cuerpo)),
                $"{ctx}: cuerpo distinto.\nPython {r.GetProperty("body").GetRawText()[..Math.Min(600, r.GetProperty("body").GetRawText().Length)]}\n.NET {cuerpo.GetRawText()[..Math.Min(600, cuerpo.GetRawText().Length)]}");
            Assert.StartsWith("application/json", resp.Content.Headers.ContentType?.ToString());
            Assert.Equal("no-store", resp.Headers.CacheControl?.ToString());
            foreach (var h in r.GetProperty("resp_headers").EnumerateObject().Where(h => h.Name == "Content-Disposition"))
            {
                Assert.Equal(h.Value.GetString(), resp.Content.Headers.ContentDisposition?.ToString());
            }
            n++;
        }
        Assert.Equal(32, n);
    }

    [Fact]
    public async Task OtroMetodo_NoSeAtiende()
    {
        using var http = new HttpClient();
        var r = await http.PostAsync($"http://127.0.0.1:{_api.Puerto}/api/status", new StringContent("{}"));
        Assert.Equal(501, (int)r.StatusCode);
    }
}
