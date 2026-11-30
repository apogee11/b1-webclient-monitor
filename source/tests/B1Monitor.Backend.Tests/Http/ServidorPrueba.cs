using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using B1Monitor.Backend.Core.Http;

namespace B1Monitor.Backend.Tests.ApiHttp;

/// <summary>Reserva puertos de prueba en 18600-18799 (nunca 8898/8899/8901/443 ni puertos de SAP).</summary>
public static class PuertosHttp
{
    private static int _siguiente = 18600;
    private static readonly object Cerrojo = new();

    public static int Obtener()
    {
        lock (Cerrojo)
        {
            for (var i = 0; i < 200; i++)
            {
                var p = _siguiente++;
                if (_siguiente > 18799)
                {
                    _siguiente = 18600;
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
        throw new InvalidOperationException("Sin puertos libres en 18600-18799.");
    }
}

/// <summary>Respuesta HTTP ya leída.</summary>
public sealed record Resp(int Codigo, string Texto, HttpResponseMessage Msg)
{
    public JsonElement Json => JsonDocument.Parse(Texto.Length == 0 ? "{}" : Texto).RootElement;
}

/// <summary>Backend .NET en proceso con BD, ajustes y topología temporales (token <c>test-token-0001</c>).</summary>
public sealed class ServidorPrueba : IDisposable
{
    public const string Token = "test-token-0001";
    public const string Detector = "det-test";

    public ServidorPrueba(Action<string, string>? preparar = null, string? uiDist = null, double persist = 1.0)
    {
        Carpeta = Path.Combine(Path.GetTempPath(), "b1m_http_" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(Carpeta);
        Bd = Path.Combine(Carpeta, "test.sqlite");
        SettingsRuta = Path.Combine(Carpeta, "runtime_settings.json");
        var topo = Path.Combine(Carpeta, "topology.json");
        File.WriteAllText(topo, JsonSerializer.Serialize(new[] { new { name = Detector, token = Token } }));
        preparar?.Invoke(Carpeta, SettingsRuta);
        Puerto = PuertosHttp.Obtener();
        App = new BackendApp(new BackendOptions
        {
            StorePath = Bd,
            SettingsPath = SettingsRuta,
            TopologyPath = topo,
            UiDist = uiDist,
            ListenPort = Puerto,
            PersistIntervalSeconds = persist,
        });
        App.Iniciar().GetAwaiter().GetResult();
        Http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{App.Puerto}"), Timeout = TimeSpan.FromSeconds(60) };
    }

    public string Carpeta { get; }
    public string Bd { get; }
    public string SettingsRuta { get; }
    public int Puerto { get; }
    public BackendApp App { get; }
    public HttpClient Http { get; }

    public static double Ahora => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    public static string F(double v) => v.ToString("R", System.Globalization.CultureInfo.InvariantCulture);

    private static async Task<Resp> Leer(HttpResponseMessage m) => new((int)m.StatusCode, await m.Content.ReadAsStringAsync(), m);

    public async Task<Resp> Get(string ruta, Dictionary<string, string>? cab = null)
    {
        var rq = new HttpRequestMessage(HttpMethod.Get, ruta);
        foreach (var kv in cab ?? [])
        {
            rq.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
        }
        return await Leer(await Http.SendAsync(rq));
    }

    public async Task<JsonElement> GetJson(string ruta)
    {
        var r = await Get(ruta);
        Assert.Equal(200, r.Codigo);
        return r.Json;
    }

    /// <summary>PUT/POST JSON con <c>X-Monitor: 1</c> (salvo que se sobrescriba).</summary>
    public async Task<Resp> Enviar(string metodo, string ruta, object? cuerpo, Dictionary<string, string>? cab = null)
    {
        var rq = new HttpRequestMessage(new HttpMethod(metodo), ruta);
        rq.Headers.TryAddWithoutValidation("X-Monitor", "1");
        foreach (var kv in cab ?? [])
        {
            rq.Headers.Remove(kv.Key);
            rq.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
        }
        if (cuerpo is not null)
        {
            var texto = cuerpo as string ?? JsonSerializer.Serialize(cuerpo);
            rq.Content = new StringContent(texto, Encoding.UTF8, "application/json");
        }
        return await Leer(await Http.SendAsync(rq));
    }

    public async Task<Resp> Ingest(IEnumerable<object> eventos, IEnumerable<object>? res = null, string? token = null)
    {
        var cuerpo = JsonSerializer.Serialize(new { events = eventos, res = res ?? [], services = new { } });
        return await IngestCrudo(Encoding.UTF8.GetBytes(cuerpo), token);
    }

    public async Task<Resp> IngestCrudo(byte[] cuerpo, string? token = null)
    {
        var rq = new HttpRequestMessage(HttpMethod.Post, "/api/ingest") { Content = new ByteArrayContent(cuerpo) };
        rq.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        rq.Headers.TryAddWithoutValidation("Authorization", "Bearer " + (token ?? Token));
        return await Leer(await Http.SendAsync(rq));
    }

    /// <summary>Evento como lo empuja el detector (resumen + local_id).</summary>
    public static Dictionary<string, object?> EventoHttp(long localId, double ts, string service = "tcli", int status = 200,
        double dur = 40.0, string state = "done", Dictionary<string, object?>? extra = null)
    {
        var hecho = state == "done";
        var ev = new Dictionary<string, object?>
        {
            ["kind"] = "http", ["ts"] = ts, ["te"] = hecho ? ts + dur / 1000.0 : null, ["state"] = state,
            ["service"] = service, ["port"] = 9902, ["src"] = "127.0.0.1:50000", ["src_proc"] = "gate", ["src_remote"] = false,
            ["dst"] = "127.0.0.1:9902", ["proto"] = "HTTP/1.1", ["method"] = "GET", ["url"] = "/tcli/x/" + (localId % 50),
            ["status"] = hecho ? status : null, ["dur"] = hecho ? dur : null,
            ["trace"] = localId.ToString("x32"), ["local_id"] = localId,
        };
        foreach (var kv in extra ?? [])
        {
            ev[kv.Key] = kv.Value;
        }
        return ev;
    }

    public void Dispose()
    {
        Http.Dispose();
        App.Dispose();
        try
        {
            Directory.Delete(Carpeta, true);
        }
        catch (IOException)
        {
            // SQLite puede tardar en soltar el fichero: no es un fallo de la prueba
        }
    }
}
