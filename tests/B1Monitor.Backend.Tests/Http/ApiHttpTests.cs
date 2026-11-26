using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using static B1Monitor.Backend.Tests.ApiHttp.ServidorPrueba;

namespace B1Monitor.Backend.Tests.ApiHttp;

/// <summary>Port de <c>src/monitor_backend/tests/test_http.py</c> (TestApi): cada caso con su propio backend en proceso.</summary>
public class ApiHttpTests
{
    [Fact]
    public async Task Ingest_AutenticacionEIdempotencia()
    {
        using var s = new ServidorPrueba();
        var now = Ahora;
        var evs = Enumerable.Range(1, 50).Select(i => (object)EventoHttp(i, now - 60 + i, status: i % 5 != 0 ? 200 : 500)).ToList();
        Assert.Equal(401, (await s.Ingest(evs, token: "mal-token")).Codigo);
        var r = await s.Ingest(evs);
        Assert.Equal(200, r.Codigo);
        Assert.Equal(50, r.Json.GetProperty("received").GetInt32());
        Assert.Equal(200, (await s.Ingest(evs)).Codigo); // lote repetido: no duplica
        var ser = await s.GetJson($"/api/series?from={F(now - 120)}&to={F(now + 5)}");
        Assert.Equal(50, ser.GetProperty("totals").GetProperty("all").GetInt32());
        Assert.Equal(10, ser.GetProperty("totals").GetProperty("5").GetInt32());
        Assert.Equal("events", ser.GetProperty("source").GetString());
        Assert.True(ser.GetProperty("exact").GetBoolean());
        var w = await s.GetJson("/api/events/window?limit=100");
        Assert.Equal(50, w.GetProperty("items").GetArrayLength());
        Assert.Equal(50, w.GetProperty("total").GetInt32());
        Assert.True(w.GetProperty("total_exact").GetBoolean());
        Assert.Equal("id", w.GetProperty("schema")[0].GetString());
    }

    [Fact]
    public async Task Validaciones_Y_Permisos()
    {
        using var s = new ServidorPrueba();
        var now = Ahora;
        Assert.Equal(400, (await s.Get($"/api/series?from={F(now)}&to={F(now - 10)}")).Codigo);
        Assert.Equal(400, (await s.Get("/api/events/window?dir=sideways")).Codigo);
        Assert.Equal(400, (await s.Get("/api/resources/at")).Codigo);
        Assert.Equal(400, (await s.Get("/api/events/window?after=garbage")).Codigo);
        foreach (var malo in new object[] { 0, 30, -1, "abc" })
        {
            var r = await s.Enviar("PUT", "/api/settings", new { retention_seconds = malo });
            Assert.Equal(400, r.Codigo);
            Assert.True(r.Json.TryGetProperty("error", out _));
        }
        var cab = new Dictionary<string, string> { ["X-Monitor"] = "0" };
        Assert.Equal(403, (await s.Enviar("PUT", "/api/settings", new { retention_seconds = 7200 }, cab)).Codigo);
        Assert.Equal(403, (await s.Enviar("POST", "/api/history/clear", new { confirm = true }, cab)).Codigo);
        Assert.Equal(2592000, (await s.GetJson("/api/settings")).GetProperty("retention_seconds").GetInt64());
    }

    [Fact]
    public async Task EndpointsDeCompatibilidad()
    {
        using var s = new ServidorPrueba();
        var now = Ahora;
        await s.Ingest(Enumerable.Range(0, 10).Select(i => (object)EventoHttp(900 + i, now - 30 + i)));
        var r = await s.GetJson("/api/events?page_size=5&order=desc");
        Assert.Equal(5, r.GetProperty("items").GetArrayLength());
        Assert.True(r.TryGetProperty("total_pages", out _));
        var t = await s.GetJson($"/api/timeline?from_ts={F(now - 3600)}&to_ts={F(now + 5)}&resolution=60");
        Assert.True(t.GetArrayLength() > 0);
        Assert.True(t[0].TryGetProperty("bucket_start", out _));
        Assert.True(t[0].TryGetProperty("by_service", out _));
    }

    [Fact]
    public async Task Sse_ReanudaConLastEventId()
    {
        using var s = new ServidorPrueba();
        var now = Ahora;
        await s.Ingest(Enumerable.Range(0, 30).Select(i => (object)EventoHttp(2000 + i, now - 10 + i * 0.1)));
        var todo = await Snapshot(s, null);
        var ids = todo.GetProperty("events").EnumerateArray().Select(r => r[0].GetInt64()).OrderBy(x => x).ToList();
        var corte = ids[^10];
        var snap = await Snapshot(s, corte.ToString());
        Assert.True(snap.GetProperty("resumed").GetBoolean());
        var got = snap.GetProperty("events").EnumerateArray().Select(r => r[0].GetInt64()).Where(i => i > corte).OrderBy(x => x).ToList();
        Assert.Equal(ids.Where(i => i > corte).ToList(), got);
        Assert.False(snap.GetProperty("gap").GetBoolean());
        Assert.True(snap.TryGetProperty("server_time", out _));
    }

    private static async Task<JsonElement> Snapshot(ServidorPrueba s, string? lastEventId)
    {
        var rq = new HttpRequestMessage(HttpMethod.Get, "/api/stream/full");
        if (lastEventId is not null)
        {
            rq.Headers.TryAddWithoutValidation("Last-Event-ID", lastEventId);
        }
        using var resp = await s.Http.SendAsync(rq, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(200, (int)resp.StatusCode);
        Assert.Equal("text/event-stream", resp.Content.Headers.ContentType!.MediaType);
        using var rd = new StreamReader(await resp.Content.ReadAsStreamAsync());
        string? evento = null;
        long? eid = null;
        while (await rd.ReadLineAsync() is { } linea)
        {
            if (linea.StartsWith("id: ", StringComparison.Ordinal))
            {
                eid = long.Parse(linea[4..]);
            }
            else if (linea.StartsWith("event: ", StringComparison.Ordinal))
            {
                evento = linea[7..];
            }
            else if (linea.StartsWith("data: ", StringComparison.Ordinal) && evento == "snapshot")
            {
                var data = JsonDocument.Parse(linea[6..]).RootElement.Clone();
                if (data.GetProperty("events").GetArrayLength() > 0)
                {
                    Assert.NotNull(eid); // el snapshot lleva `id:` con el hwm
                }
                return data;
            }
        }
        throw new InvalidOperationException("SSE sin snapshot");
    }

    [Fact]
    public async Task Recursos_IngestaYConsulta()
    {
        using var s = new ServidorPrueba();
        var now = Ahora;
        var res = Enumerable.Range(0, 10).Select(i => i * 3).Select(k => (object)new Dictionary<string, object?>
        {
            ["t"] = now - 30 + k,
            ["sys"] = new Dictionary<string, object?> { ["cpu"] = 10.0 + k, ["mem_used"] = 1, ["mem_total"] = 2, ["ncpu"] = 4 },
            ["svc"] = new Dictionary<string, object?> { ["tcli"] = new Dictionary<string, object?> { ["cpu"] = 1.0, ["ws"] = 5, ["pids"] = new[] { 1 } } },
            ["slnodes"] = new Dictionary<string, object?>(),
        }).ToList();
        var r = await s.Ingest([], res);
        Assert.Equal(200, r.Codigo);
        Assert.Equal(10, r.Json.GetProperty("res_received").GetInt32());
        await s.Ingest([], res); // reenvío
        var at = await s.GetJson($"/api/resources/at?ts={F(now)}");
        Assert.False(at.GetProperty("gap").GetBoolean());
        Assert.Equal("raw", at.GetProperty("tier").GetString());
        Assert.True(at.GetProperty("sample").TryGetProperty("sys", out _));
        Assert.Equal("det-test", at.GetProperty("detector").GetString());
        var far = await s.GetJson($"/api/resources/at?ts={F(now - 3600)}");
        Assert.True(far.GetProperty("gap").GetBoolean());
        Assert.Equal(JsonValueKind.Null, far.GetProperty("sample").ValueKind);
        var rng = await s.GetJson($"/api/resources/range?from={F(now - 60)}&to={F(now)}");
        Assert.True(rng.GetProperty("samples").GetArrayLength() >= 2);
        Assert.Equal("raw", rng.GetProperty("tier").GetString());
        Assert.DoesNotContain("pids", rng.GetProperty("samples")[0].GetProperty("svc").GetProperty("tcli").GetRawText());
    }

    [Fact]
    public async Task Sesiones_At()
    {
        using var s = new ServidorPrueba();
        var now = Ahora;
        var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes("{\"sid\": \"WC-SID-1\"}")).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        var who = EventoHttp(3000, now - 5, extra: new()
        {
            ["url"] = "/tcli/service/data/user.svc",
            ["req_headers"] = new[] { new[] { "Authorization", $"Bearer aaa.{payload}.bbb" }, new[] { "User-Agent", "Chrome/1" } },
            ["res_body"] = new Dictionary<string, object?>
            {
                ["enc_kind"] = "text",
                ["data"] = JsonSerializer.Serialize(new { data = new { user = "manager", fullName = "Mgr", schema = "SBO" } }),
            },
        });
        await s.Ingest([who]);
        var live = await s.GetJson("/api/sessions");
        Assert.Equal(1, live.GetProperty("active_count").GetInt32());
        Assert.Equal("manager", live.GetProperty("webclient")[0].GetProperty("user").GetString());
        var past = await s.GetJson($"/api/sessions?at={F(now - 3600)}");
        Assert.Equal(0, past.GetProperty("active_count").GetInt32());
        Assert.Equal(now - 3600, past.GetProperty("server_time").GetDouble(), 3);
        var mid = await s.GetJson($"/api/sessions?at={F(now + 1 - 40)}");
        Assert.True(mid.TryGetProperty("webclient", out _));
    }

    [Fact]
    public async Task SinSecretosEnDisco_MientrasCorre()
    {
        using var s = new ServidorPrueba();
        var now = Ahora;
        var login = EventoHttp(3500, now - 2, service: "servicelayer", extra: new()
        {
            ["url"] = "/b1s/v1/Login?password=PwLeak123",
            ["method"] = "POST",
            ["req_headers"] = new[] { new[] { "Cookie", "B1SESSION=CookieLeak456" }, new[] { "Authorization", "Basic BasicLeak789" } },
            ["req_body"] = new Dictionary<string, object?>
            {
                ["enc_kind"] = "text",
                ["data"] = JsonSerializer.Serialize(new { UserName = "u", Password = "PwLeak123", CompanyDB = "C" }),
            },
            ["res_body"] = new Dictionary<string, object?>
            {
                ["enc_kind"] = "text",
                ["data"] = JsonSerializer.Serialize(new { SessionId = "SessionLeakABCDEF", SessionTimeout = 30 }),
            },
        });
        await s.Ingest([login]);
        await s.Get($"/api/sessions?at={F(now - 3600)}"); // fuerza el volcado de sesiones
        var blob = new List<byte>();
        foreach (var suf in new[] { "", "-wal" })
        {
            try
            {
                using var fs = new FileStream(s.Bd + suf, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var ms = new MemoryStream();
                fs.CopyTo(ms);
                blob.AddRange(ms.ToArray());
            }
            catch (IOException)
            {
            }
        }
        Assert.True(blob.Count > 1000);
        var texto = Encoding.Latin1.GetString([.. blob]);
        foreach (var aguja in new[] { "PwLeak123", "CookieLeak456", "BasicLeak789", "SessionLeakABCDEF" })
        {
            Assert.DoesNotContain(aguja, texto);
        }
        var sess = (await s.GetJson("/api/sessions")).GetProperty("servicelayer");
        Assert.Contains(sess.EnumerateArray(), x => x.GetProperty("user").GetString() == "u");
        Assert.DoesNotContain("SessionLeakABCDEF", sess.GetRawText());
        var id = (await s.GetJson("/api/events/window?limit=1")).GetProperty("items")[0][0].GetInt64();
        var ev = await s.GetJson($"/api/event/{id}");
        Assert.True(ev.GetProperty("detail_stripped").GetBoolean());
        Assert.False(ev.TryGetProperty("req_headers", out _));
    }

    [Fact]
    public async Task HistorialClear()
    {
        using var s = new ServidorPrueba();
        await s.Ingest(Enumerable.Range(0, 5).Select(i => (object)EventoHttp(4000 + i, Ahora - 5)));
        Assert.Equal(400, (await s.Enviar("POST", "/api/history/clear", new { })).Codigo);
        Assert.Equal(400, (await s.Enviar("POST", "/api/history/clear", new { confirm = false })).Codigo);
        var r = await s.Enviar("POST", "/api/history/clear", new { confirm = true });
        Assert.Equal(200, r.Codigo);
        Assert.True(r.Json.GetProperty("ok").GetBoolean());
        Assert.True(r.Json.GetProperty("deleted_events").GetInt64() >= 5);
        Assert.True(r.Json.TryGetProperty("freed_mb", out _));
        Assert.Equal(0, (await s.GetJson("/api/events/window")).GetProperty("total").GetInt32());
        Assert.Equal(0, (await s.GetJson($"/api/series?from={F(Ahora - 3600)}")).GetProperty("totals").GetProperty("all").GetInt32());
        Assert.Equal(400, (await s.Enviar("POST", "/api/clear", new { })).Codigo);
        Assert.Equal(200, (await s.Ingest([EventoHttp(1, Ahora - 1)])).Codigo);
        Assert.Equal(1, (await s.GetJson("/api/events/window")).GetProperty("total").GetInt32());
    }
}

/// <summary>Port de TestRetentionLowered y TestPersistedRetention.</summary>
public class RetencionHttpTests
{
    [Fact]
    public async Task BajarLaRetencionPurgaAlMomento()
    {
        using var s = new ServidorPrueba();
        var now = Ahora;
        var evs = Enumerable.Range(1, 2000).Select(i => (object)EventoHttp(i, now - 6 * 3600 + i * 5)).ToList();
        evs.AddRange(Enumerable.Range(1, 100).Select(i => (object)EventoHttp(5000 + i, now - 300 + i)));
        await s.Ingest(evs);
        var s0 = await s.GetJson($"/api/series?from={F(now - 7 * 3600)}&to={F(now)}&res=3600");
        Assert.Equal(2100, s0.GetProperty("totals").GetProperty("all").GetInt32());
        var r = await s.Enviar("PUT", "/api/settings", new { retention_seconds = 3600 });
        Assert.Equal(200, r.Codigo);
        Assert.Equal(3600, r.Json.GetProperty("retention_seconds").GetInt64());
        Assert.Contains(r.Json.GetProperty("purge").GetProperty("state").GetString(), new[] { "running", "done" });
        var s1 = await s.GetJson($"/api/series?from={F(now - 7 * 3600)}&to={F(now)}&res=3600");
        Assert.True(s1.TryGetProperty("clamped_from", out var cf) && cf.ValueKind != JsonValueKind.Null && cf.ValueKind != JsonValueKind.False);
        Assert.Equal(100, s1.GetProperty("totals").GetProperty("all").GetInt32());
        JsonElement st = default;
        var t0 = DateTime.UtcNow;
        while ((DateTime.UtcNow - t0).TotalSeconds < 30)
        {
            st = await s.GetJson("/api/settings");
            if (st.GetProperty("purge").GetProperty("state").GetString() == "done")
            {
                break;
            }
            await Task.Delay(300);
        }
        Assert.Equal("done", st.GetProperty("purge").GetProperty("state").GetString());
        Assert.Equal(2000, st.GetProperty("purge").GetProperty("deleted").GetInt64());
        Assert.Equal("retention_lowered", st.GetProperty("purge").GetProperty("reason").GetString());
        var w = await s.GetJson($"/api/events/window?limit=700&from_ts={F(now - 7 * 3600)}");
        Assert.Equal(100, w.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task AjustesHeredadosConCeroSeMigranAlArrancar()
    {
        using var s = new ServidorPrueba((_, ajustes) => File.WriteAllText(ajustes,
            "{\"poll_interval_seconds\": 10.0, \"retention_seconds\": 0, \"purge_interval_seconds\": 300}"));
        var a = await s.GetJson("/api/settings");
        Assert.Equal(2592000, a.GetProperty("retention_seconds").GetInt64());
        Assert.Equal(60, a.GetProperty("purge_interval_seconds").GetInt64());
        Assert.Equal(1024, a.GetProperty("max_db_mb").GetInt64());
    }
}

/// <summary>Casos propios de la capa HTTP .NET (guardas, tamaños, SPA, estáticos, CORS...).</summary>
public class RouterHttpTests
{
    private static async Task<Resp> Crudo(ServidorPrueba s, HttpRequestMessage rq)
    {
        var m = await s.Http.SendAsync(rq);
        return new Resp((int)m.StatusCode, await m.Content.ReadAsStringAsync(), m);
    }

    [Fact]
    public async Task HostNoLoopback_403()
    {
        using var s = new ServidorPrueba();
        var rq = new HttpRequestMessage(HttpMethod.Get, "/api/status");
        rq.Headers.Host = "otro.com";
        var r = await Crudo(s, rq);
        Assert.Equal(403, r.Codigo);
        Assert.Equal("host not allowed", r.Json.GetProperty("error").GetString());
        var op = new HttpRequestMessage(HttpMethod.Options, "/api/status");
        op.Headers.Host = "otro.com:8899";
        Assert.Equal(403, (await Crudo(s, op)).Codigo);
        var ok = new HttpRequestMessage(HttpMethod.Get, "/api/status");
        ok.Headers.Host = "localhost:1234";
        Assert.Equal(200, (await Crudo(s, ok)).Codigo);
    }

    [Fact]
    public async Task Ingest_ContentLengthExcesivo_400()
    {
        using var s = new ServidorPrueba();
        // solo cabeceras (sin cuerpo): el servidor responde 400 sin leer y cierra; con cuerpo real la respuesta compite con el reset
        using var tcp = new System.Net.Sockets.TcpClient();
        await tcp.ConnectAsync("127.0.0.1", s.App.Puerto);
        var stream = tcp.GetStream();
        var cab = string.Join(((char)13).ToString() + (char)10, "POST /api/ingest HTTP/1.1", "Host: 127.0.0.1", $"Authorization: Bearer {Token}", $"Content-Length: {9 * 1024 * 1024}", "Connection: close", "", "");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(cab));
        using var rd = new StreamReader(stream, Encoding.UTF8);
        var texto = await rd.ReadToEndAsync();
        Assert.StartsWith("HTTP/1.1 400", texto);
        Assert.Contains("Content-Length", texto);
    }

    [Fact]
    public async Task Ingest_SinContentLength_Chunked_400()
    {
        using var s = new ServidorPrueba();
        var rq = new HttpRequestMessage(HttpMethod.Post, "/api/ingest")
        {
            Content = new PushStreamLikeContent(Encoding.UTF8.GetBytes("{\"events\":[]}")),
        };
        rq.Headers.TransferEncodingChunked = true;
        rq.Headers.TryAddWithoutValidation("Authorization", "Bearer " + Token);
        var r = await Crudo(s, rq);
        Assert.Equal(400, r.Codigo);
    }

    [Fact]
    public async Task Ingest_JsonInvalido_400()
    {
        using var s = new ServidorPrueba();
        var r = await s.IngestCrudo(Encoding.UTF8.GetBytes("{no es json"));
        Assert.Equal(400, r.Codigo);
        Assert.Equal("invalid JSON", r.Json.GetProperty("error").GetString());
        Assert.Equal(400, (await s.IngestCrudo(Encoding.UTF8.GetBytes("[1,2]"))).Codigo);
        var sinToken = new HttpRequestMessage(HttpMethod.Post, "/api/ingest") { Content = new StringContent("{}") };
        Assert.Equal(401, (await Crudo(s, sinToken)).Codigo);
    }

    [Fact]
    public async Task Put_JsonInvalido_400()
    {
        using var s = new ServidorPrueba();
        Assert.Equal(400, (await s.Enviar("PUT", "/api/settings", "{no json")).Codigo);
        Assert.Equal(400, (await s.Enviar("POST", "/api/history/clear", "{no json")).Codigo);
    }

    [Fact]
    public async Task Spa_YEstaticos()
    {
        var dist = Path.Combine(Path.GetTempPath(), "b1m_dist_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(dist, "sub"));
        File.WriteAllText(Path.Combine(dist, "index.html"), "<html>UI</html>");
        File.WriteAllText(Path.Combine(dist, "app.js"), "var x=1;");
        File.WriteAllText(Path.Combine(dist, "sub", "a.css"), "a{}");
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(dist)!, "secreto-" + Path.GetFileName(dist) + ".txt"), "no");
        try
        {
            using var s = new ServidorPrueba(uiDist: dist);
            foreach (var ruta in new[] { "/", "/traffic", "/resources", "/traffic/" })
            {
                var r = await s.Get(ruta);
                Assert.Equal(200, r.Codigo);
                Assert.Equal("<html>UI</html>", r.Texto);
                Assert.StartsWith("text/html", r.Msg.Content.Headers.ContentType!.ToString());
                Assert.Equal("no-store", r.Msg.Headers.CacheControl!.ToString());
            }
            var js = await s.Get("/app.js");
            Assert.Equal(200, js.Codigo);
            Assert.Equal("var x=1;", js.Texto);
            Assert.Contains("javascript", js.Msg.Content.Headers.ContentType!.MediaType);
            Assert.Equal("a{}", (await s.Get("/sub/a.css")).Texto);
            Assert.Equal(404, (await s.Get("/nada.js")).Codigo);
            Assert.Equal(404, (await s.Get("/sub")).Codigo);
            // traversal: nunca se sirve nada fuera de dist
            foreach (var t in new[] { "/../secreto-" + Path.GetFileName(dist) + ".txt", "/%2e%2e/secreto-" + Path.GetFileName(dist) + ".txt",
                         "/..%2fsecreto-" + Path.GetFileName(dist) + ".txt", "/sub/../../secreto-" + Path.GetFileName(dist) + ".txt" })
            {
                var r = await s.Get(t);
                Assert.NotEqual("no", r.Texto);
                Assert.Equal(404, r.Codigo);
            }
        }
        finally
        {
            Directory.Delete(dist, true);
            File.Delete(Path.Combine(Path.GetDirectoryName(dist)!, "secreto-" + Path.GetFileName(dist) + ".txt"));
        }
    }

    [Fact]
    public async Task SinDist_UiNoConstruida()
    {
        using var s = new ServidorPrueba();
        var r = await s.Get("/");
        Assert.Equal(200, r.Codigo);
        Assert.Equal("UI not built", r.Json.GetProperty("error").GetString());
        Assert.Equal("run npm run build or npm start", r.Json.GetProperty("message").GetString());
        Assert.Equal(404, (await s.Get("/app.js")).Codigo);
    }

    [Fact]
    public async Task Cors_Options_Origen()
    {
        using var s = new ServidorPrueba();
        var rq = new HttpRequestMessage(HttpMethod.Options, "/api/settings");
        rq.Headers.TryAddWithoutValidation("Origin", "http://127.0.0.1:8908");
        var r = await Crudo(s, rq);
        Assert.Equal(204, r.Codigo);
        Assert.Equal("http://127.0.0.1:8908", r.Msg.Headers.GetValues("Access-Control-Allow-Origin").Single());
        Assert.Equal("false", r.Msg.Headers.GetValues("Access-Control-Allow-Credentials").Single());
        Assert.Equal("GET, PUT, POST, OPTIONS", r.Msg.Headers.GetValues("Access-Control-Allow-Methods").Single());
        var ajeno = new HttpRequestMessage(HttpMethod.Options, "/api/settings");
        ajeno.Headers.TryAddWithoutValidation("Origin", "http://evil.com:8908");
        var r2 = await Crudo(s, ajeno);
        Assert.Equal(204, r2.Codigo);
        Assert.False(r2.Msg.Headers.Contains("Access-Control-Allow-Origin"));
        var get = new HttpRequestMessage(HttpMethod.Get, "/api/status");
        get.Headers.TryAddWithoutValidation("Origin", "http://localhost:8908");
        Assert.Equal("http://localhost:8908", (await Crudo(s, get)).Msg.Headers.GetValues("Access-Control-Allow-Origin").Single());
    }

    [Fact]
    public async Task MetodoNoSoportado_501()
    {
        using var s = new ServidorPrueba();
        var r = await Crudo(s, new HttpRequestMessage(HttpMethod.Delete, "/api/status"));
        Assert.Equal(501, r.Codigo);
    }

    [Fact]
    public async Task Rutas404()
    {
        using var s = new ServidorPrueba();
        var r = await s.Get("/api/no-existe");
        Assert.Equal(404, r.Codigo);
        Assert.Equal("not found", r.Json.GetProperty("error").GetString());
        Assert.Equal(404, (await s.Get("/api/event/abc")).Codigo);
        Assert.Equal(404, (await s.Get("/api/event/999999")).Codigo);
        Assert.Equal(404, (await s.Enviar("PUT", "/api/otra", new { })).Codigo);
        Assert.Equal(404, (await s.Enviar("POST", "/api/otra", new { })).Codigo);
    }

    [Fact]
    public async Task Export_ConContentDisposition()
    {
        using var s = new ServidorPrueba();
        await s.Ingest(Enumerable.Range(0, 3).Select(i => (object)EventoHttp(i + 1, Ahora - 5 + i)));
        var r = await s.Get("/api/export");
        Assert.Equal(200, r.Codigo);
        Assert.Equal("attachment; filename=\"b1monitor-export.json\"", r.Msg.Content.Headers.ContentDisposition?.ToString()
            ?? string.Join(",", r.Msg.Headers.GetValues("Content-Disposition")));
        Assert.Equal(JsonValueKind.Array, r.Json.ValueKind);
        Assert.Equal(3, r.Json.GetArrayLength());
    }

    [Fact]
    public async Task Status_Detectores_Config()
    {
        using var s = new ServidorPrueba();
        await s.Ingest([EventoHttp(1, Ahora - 1)]);
        var st = await s.GetJson("/api/status");
        Assert.Equal(1, st.GetProperty("ingest").GetProperty("det-test").GetProperty("events").GetInt32());
        var d = (await s.GetJson("/api/detectors")).GetProperty("detectors")[0];
        Assert.True(d.GetProperty("up").GetBoolean());
        Assert.Equal("det-test", (await s.GetJson("/api/config")).GetProperty("detectors")[0].GetString());
    }
}

/// <summary>Contenido sin longitud conocida (fuerza Transfer-Encoding: chunked).</summary>
internal sealed class PushStreamLikeContent(byte[] datos) : HttpContent
{
    protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) =>
        stream.WriteAsync(datos).AsTask();

    protected override bool TryComputeLength(out long length)
    {
        length = 0;
        return false;
    }
}
