using System.Net;
using System.Text.Json;
using B1Monitor.Backend.Core.Http;

namespace B1Monitor.Backend.Tests.ApiHttp;

/// <summary>B10: canal SSE (<c>/api/stream</c>): snapshot, batch posteriores, reanudación, ping, límite de clientes y bajas limpias.</summary>
public sealed class SseTests : IAsyncLifetime
{
    private string _carpeta = "";
    private BackendApp _app = null!;
    private HttpClient _http = null!;

    public async Task InitializeAsync() => await Arrancar(64);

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

    private async Task Arrancar(int maxSse)
    {
        _carpeta = Path.Combine(Path.GetTempPath(), "b1m_sse_" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(_carpeta);
        var topo = Path.Combine(_carpeta, "topology.json");
        File.WriteAllText(topo, """[{"name":"d","token":"test-token-0001"}]""");
        _app = new BackendApp(new BackendOptions
        {
            StorePath = Path.Combine(_carpeta, "t.sqlite"),
            SettingsPath = Path.Combine(_carpeta, "rs.json"),
            TopologyPath = topo,
            ListenPort = PuertosHttp.Obtener(),
            FullFlushInterval = 0.5,
            SsePingSeconds = 0.6,
            MaxSseClients = maxSse,
        });
        await _app.Iniciar();
        _http = new HttpClient(new SocketsHttpHandler { UseProxy = false, PooledConnectionLifetime = TimeSpan.FromSeconds(1) })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{_app.Puerto}"),
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    private sealed record Mensaje(string? Id, string Evento, string Datos);

    /// <summary>Un cliente SSE: lee mensajes (y pings) del cuerpo.</summary>
    private sealed class Cliente : IDisposable
    {
        private readonly HttpResponseMessage _resp;
        private readonly StreamReader _lector;
        public int Pings;

        private Cliente(HttpResponseMessage resp, StreamReader lector)
        {
            _resp = resp;
            _lector = lector;
        }

        public HttpResponseMessage Respuesta => _resp;

        public static async Task<Cliente> Abrir(HttpClient http, string? lastId = null)
        {
            var rq = new HttpRequestMessage(HttpMethod.Get, "/api/stream");
            if (lastId is not null)
            {
                rq.Headers.TryAddWithoutValidation("Last-Event-ID", lastId);
            }
            var r = await http.SendAsync(rq, HttpCompletionOption.ResponseHeadersRead);
            return new Cliente(r, new StreamReader(await r.Content.ReadAsStreamAsync()));
        }

        public async Task<Mensaje> Siguiente(double segundos = 8)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(segundos));
            string? id = null, ev = null;
            var datos = new List<string>();
            while (true)
            {
                var linea = await _lector.ReadLineAsync(cts.Token) ?? throw new EndOfStreamException("el servidor cerró el canal");
                if (linea.StartsWith(": ping", StringComparison.Ordinal))
                {
                    Pings++;
                }
                else if (linea.StartsWith("id: ", StringComparison.Ordinal))
                {
                    id = linea[4..];
                }
                else if (linea.StartsWith("event: ", StringComparison.Ordinal))
                {
                    ev = linea[7..];
                }
                else if (linea.StartsWith("data: ", StringComparison.Ordinal))
                {
                    datos.Add(linea[6..]);
                }
                else if (linea.Length == 0 && ev is not null)
                {
                    return new Mensaje(id, ev, string.Concat(datos));
                }
            }
        }

        public void Dispose()
        {
            _lector.Dispose();
            _resp.Dispose();
        }
    }

    private static object Evento(long localId) => new Dictionary<string, object?>
    {
        ["kind"] = "http", ["ts"] = ServidorPrueba.Ahora - 1, ["te"] = ServidorPrueba.Ahora - 0.9, ["state"] = "done",
        ["service"] = "tcli", ["port"] = 9902, ["method"] = "GET", ["url"] = "/tcli/x/" + localId, ["status"] = 200,
        ["dur"] = 40.0, ["trace"] = localId.ToString("x32"), ["local_id"] = localId,
    };

    private async Task Ingestar(params long[] ids)
    {
        var cuerpo = JsonSerializer.Serialize(new { events = ids.Select(Evento), res = Array.Empty<object>(), services = new { } });
        var rq = new HttpRequestMessage(HttpMethod.Post, "/api/ingest") { Content = new StringContent(cuerpo, System.Text.Encoding.UTF8, "application/json") };
        rq.Headers.TryAddWithoutValidation("Authorization", "Bearer test-token-0001");
        var r = await _http.SendAsync(rq);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
    }

    private static async Task Esperar(Func<bool> condicion, double segundos = 8)
    {
        var fin = DateTime.UtcNow.AddSeconds(segundos);
        while (!condicion() && DateTime.UtcNow < fin)
        {
            await Task.Delay(50);
        }
        Assert.True(condicion());
    }

    [Fact]
    public async Task SnapshotYLuegoBatchAlIngestarConIdYSinBuffering()
    {
        await Ingestar(1, 2, 3);
        using var c = await Cliente.Abrir(_http);
        Assert.Equal("text/event-stream", c.Respuesta.Content.Headers.ContentType!.MediaType);
        Assert.Null(c.Respuesta.Content.Headers.ContentLength);
        Assert.Equal("no-store", c.Respuesta.Headers.CacheControl!.ToString());
        var snap = await c.Siguiente(3);
        Assert.Equal("snapshot", snap.Evento);
        var s = JsonDocument.Parse(snap.Datos).RootElement;
        Assert.Equal("full", s.GetProperty("channel").GetString());
        Assert.Equal(3, s.GetProperty("events").GetArrayLength());
        Assert.False(s.GetProperty("resumed").GetBoolean());
        Assert.Equal(snap.Id, s.GetProperty("hwm").GetInt64().ToString());

        await Ingestar(4, 5);
        var batch = await c.Siguiente();
        Assert.Equal("batch", batch.Evento);
        var b = JsonDocument.Parse(batch.Datos).RootElement;
        var ids = b.GetProperty("items").EnumerateArray().Where(i => i[0].GetString() == "ev").Select(i => i[1][0].GetInt64()).ToList();
        Assert.Equal([4L, 5L], ids.Where(i => i > 3)); // los 1-3 pendientes de volcar también viajan (como en el Python)
        Assert.Equal(5, b.GetProperty("hwm").GetInt64());
        Assert.Equal("5", batch.Id);
    }

    [Fact]
    public async Task LaReanudacionConLastEventIdTraeSoloLosPosteriores()
    {
        await Ingestar(1, 2, 3, 4, 5, 6);
        long hwm;
        using (var c = await Cliente.Abrir(_http))
        {
            hwm = JsonDocument.Parse((await c.Siguiente(3)).Datos).RootElement.GetProperty("hwm").GetInt64();
        }
        await Ingestar(7, 8);
        using var c2 = await Cliente.Abrir(_http, hwm.ToString());
        var s = JsonDocument.Parse((await c2.Siguiente(3)).Datos).RootElement;
        Assert.True(s.GetProperty("resumed").GetBoolean());
        Assert.False(s.GetProperty("gap").GetBoolean());
        var ids = s.GetProperty("events").EnumerateArray().Select(e => e[0].GetInt64()).Where(i => i > hwm).Order().ToList();
        Assert.Equal([hwm + 1, hwm + 2], ids);
    }

    [Fact]
    public async Task UnClienteSinTraficoRecibePing()
    {
        using var c = await Cliente.Abrir(_http);
        await c.Siguiente(3); // snapshot
        await Ingestar(1);
        await c.Siguiente(); // batch; en medio llegan pings
        await Task.Delay(1500);
        await Ingestar(2);
        await c.Siguiente();
        Assert.True(c.Pings >= 1, "no llegó ningún ': ping' con el canal en silencio");
    }

    [Fact]
    public async Task VeinteClientesRecibenTodoYLasBajasNoDejanFugas()
    {
        var clientes = new List<Cliente>();
        for (var i = 0; i < 20; i++)
        {
            var c = await Cliente.Abrir(_http);
            await c.Siguiente(3);
            clientes.Add(c);
        }
        Assert.Equal(20, _app.SseActivos);
        Assert.Equal(20, _app.Agregador.NumSuscriptores);
        await Ingestar(1, 2);
        foreach (var c in clientes)
        {
            var m = await c.Siguiente();
            Assert.Equal("batch", m.Evento);
        }
        foreach (var c in clientes)
        {
            c.Dispose();
        }
        await Ingestar(3);
        await Esperar(() => _app.SseActivos == 0 && _app.Agregador.NumSuscriptores == 0, 10);
    }

    [Fact]
    public async Task ElLimiteDeClientesDa503YLiberaElHuecoAlCerrar()
    {
        await _app.DisposeAsync();
        _http.Dispose();
        await Arrancar(2);
        var a = await Cliente.Abrir(_http);
        var b = await Cliente.Abrir(_http);
        await a.Siguiente(3);
        await b.Siguiente(3);
        using (var tercero = await Cliente.Abrir(_http))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, tercero.Respuesta.StatusCode);
        }
        a.Dispose();
        await Ingestar(1);
        await Esperar(() => _app.SseActivos == 1, 10);
        using var cuarto = await Cliente.Abrir(_http);
        Assert.Equal(HttpStatusCode.OK, cuarto.Respuesta.StatusCode);
        b.Dispose();
    }
}
