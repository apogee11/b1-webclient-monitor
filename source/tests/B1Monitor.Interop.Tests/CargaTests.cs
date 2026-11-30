using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using B1Monitor.Interop.Tests.Support;
using Microsoft.Data.Sqlite;
using Xunit.Abstractions;

namespace B1Monitor.Interop.Tests;

/// <summary>
/// (iii) CARGA: 3 detectores simulados empujan ~50 eventos/s sostenidos al EXE publicado del backend (HTTP plano, datos temporales)
/// durante 5 minutos mientras 2 clientes SSE escuchan y se consultan series (15 min) y ventana de eventos cada 5 s.
/// Solo con <c>B1M_CARGA=1</c>; <c>B1M_CARGA_SEGUNDOS</c> y <c>B1M_CARGA_EVS</c> cambian duración (300) y ritmo total (50).
/// Ejecutar: <c>$env:B1M_CARGA=1; dotnet test --filter Categoria=Carga --logger "console;verbosity=detailed"</c>.
/// </summary>
[Trait("Categoria", "Carga")]
public sealed class CargaTests(ITestOutputHelper salida)
{
    private static readonly string[] Detectores = ["det-carga-1", "det-carga-2", "det-carga-3"];

    [FactCarga]
    public async Task CincuentaEventosPorSegundo_TresDetectores_SinPerdidaNiDuplicados()
    {
        var segundos = int.Parse(Environment.GetEnvironmentVariable("B1M_CARGA_SEGUNDOS") ?? "300", CultureInfo.InvariantCulture);
        var evsTotal = double.Parse(Environment.GetEnvironmentVariable("B1M_CARGA_EVS") ?? "50", CultureInfo.InvariantCulture);
        var topologia = JsonSerializer.Serialize(Detectores.Select((n, i) => new { name = n, token = $"test-token-carga-{i + 1:0000}" }));

        using var backend = new BackendExe(http: true, topologiaJson: topologia);
        backend.Iniciar();
        var proceso = backend.Proceso!;
        var pid = proceso.Id;
        var memoria = new List<(double T, long Ws, long Priv)>();
        void Muestrear(double t)
        {
            proceso.Refresh();
            lock (memoria)
            {
                memoria.Add((t, proceso.WorkingSet64, proceso.PrivateMemorySize64));
            }
        }
        Muestrear(0);
        var cpu0 = proceso.TotalProcessorTime;

        var sw = Stopwatch.StartNew();
        var hasta = DateTime.UtcNow.AddSeconds(segundos);
        using var cts = new CancellationTokenSource();
        var manejador = () => new HttpClient(new SocketsHttpHandler { UseProxy = false, PooledConnectionLifetime = TimeSpan.FromMinutes(10) })
            { Timeout = TimeSpan.FromSeconds(30) };
        var clientes = Detectores.Select(_ => manejador()).ToList();
        var sims = Detectores.Select((n, i) => new DetectorSimulado(n, $"test-token-carga-{i + 1:0000}", clientes[i], backend.IngestUrl,
            semilla: 1000 + i, eventosPorSegundo: evsTotal / Detectores.Length, intervaloS: 1.5)).ToList();

        // 2 clientes SSE
        var sse = new[] { new SseCliente(), new SseCliente() };
        var tareasSse = sse.Select(s => s.EjecutarAsync(backend.Puerto, cts.Token)).ToList();

        // consultas cada 5 s y muestreo de memoria cada 30 s
        var latSeries = new List<double>();
        var latVentana = new List<double>();
        var erroresConsulta = 0;
        var consultas = Task.Run(async () =>
        {
            using var http = manejador();
            http.BaseAddress = new Uri($"http://127.0.0.1:{backend.Puerto}");
            var ultimaMem = 0.0;
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(5000, cts.Token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                var ahora = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                latSeries.Add(await Medir(() => http.GetStringAsync($"/api/series?from={ahora - 900}&to={ahora}&res=auto"), () => erroresConsulta++));
                latVentana.Add(await Medir(() => http.GetStringAsync($"/api/events/window?ts={ahora}&dir=back&limit=50&total=1"), () => erroresConsulta++));
                if (sw.Elapsed.TotalSeconds - ultimaMem >= 30)
                {
                    ultimaMem = sw.Elapsed.TotalSeconds;
                    Muestrear(Math.Round(ultimaMem));
                }
            }
        });

        await Task.WhenAll(sims.Select(s => s.EjecutarAsync(hasta, CancellationToken.None)));
        foreach (var s in sse) { s.Midiendo = false; }
        var tCarga = sw.Elapsed.TotalSeconds;
        Muestrear(Math.Round(tCarga));
        var cpuCarga = proceso.TotalProcessorTime - cpu0;
        // margen para que se vacíen las colas (persistencia, difusión SSE) antes de contar
        await Task.Delay(15_000);
        cts.Cancel();
        await Task.WhenAll(tareasSse.Select(async t => { try { await t; } catch (OperationCanceledException) { } }));
        await consultas;
        Muestrear(Math.Round(sw.Elapsed.TotalSeconds));

        // ----- contabilidad
        var lat = sims.SelectMany(s => s.LatenciasMs).OrderBy(x => x).ToList();
        long identidades = sims.Sum(s => s.Identidades), reenvios = sims.Sum(s => s.Reenvios);
        long items = sims.Sum(s => s.ItemsEnviados), received = sims.Sum(s => s.ReceivedSuma), errores = sims.Sum(s => s.Errores);
        var lotes = sims.Sum(s => s.Lotes);

        var rutaBd = backend.RutaBd;
        long bd = new FileInfo(rutaBd).Length, wal = File.Exists(rutaBd + "-wal") ? new FileInfo(rutaBd + "-wal").Length : 0;
        long filas, distintas, conRev, pendientes;
        using (var db = new SqliteConnection($"Data Source={rutaBd};Mode=ReadOnly;Pooling=False"))
        {
            db.Open();
            long Escalar(string sql)
            {
                using var c = db.CreateCommand();
                c.CommandText = sql;
                return Convert.ToInt64(c.ExecuteScalar(), CultureInfo.InvariantCulture);
            }
            filas = Escalar("SELECT COUNT(*) FROM events");
            distintas = Escalar("SELECT COUNT(*) FROM (SELECT DISTINCT detector, detector_local_id FROM events)");
            conRev = Escalar("SELECT COUNT(*) FROM events WHERE rev>1");
            pendientes = Escalar("SELECT COUNT(*) FROM events WHERE data LIKE '%\"state\":\"pending\"%' OR data LIKE '%\"state\": \"pending\"%'");
        }

        var resumen = new JsonObject
        {
            ["fecha"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
            ["segundos_carga"] = Math.Round(tCarga, 1),
            ["eventos_por_segundo_objetivo"] = evsTotal,
            ["identidades_enviadas"] = identidades,
            ["reenvios_rev"] = reenvios,
            ["items_enviados"] = items,
            ["received_suma"] = received,
            ["lotes_ok"] = lotes,
            ["errores_post"] = errores,
            ["ingest_ms"] = new JsonObject
            {
                ["p50"] = Pct(lat, 50), ["p95"] = Pct(lat, 95), ["p99"] = Pct(lat, 99), ["max"] = lat.Count == 0 ? 0 : Math.Round(lat[^1], 2), ["n"] = lat.Count,
            },
            ["bd"] = new JsonObject { ["filas_events"] = filas, ["identidades_distintas"] = distintas, ["con_rev_mayor_1"] = conRev, ["pending_residuales"] = pendientes, ["bytes_bd"] = bd, ["bytes_wal"] = wal },
            ["series_ms"] = Resumen(latSeries),
            ["window_ms"] = Resumen(latVentana),
            ["errores_consulta"] = erroresConsulta,
            ["cpu_media_pct_de_un_nucleo"] = Math.Round(cpuCarga.TotalSeconds / tCarga * 100, 1),
            ["sse"] = new JsonArray(sse.Select(s => (JsonNode)s.Resumen()).ToArray()),
            ["memoria"] = new JsonArray(memoria.Select(m => (JsonNode)new JsonObject
                { ["t_s"] = m.T, ["working_set_mb"] = Math.Round(m.Ws / 1048576.0, 1), ["private_mb"] = Math.Round(m.Priv / 1048576.0, 1) }).ToArray()),
            ["errores_detalle"] = new JsonArray(sims.SelectMany(s => s.MensajesError).Select(x => (JsonNode?)x).ToArray()),
        };
        var json = resumen.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        salida.WriteLine(json);
        var rutaSalida = Environment.GetEnvironmentVariable("B1M_CARGA_SALIDA") ?? Path.Combine(Path.GetTempPath(), "b1mon_carga_resultado.json");
        File.WriteAllText(rutaSalida, json);
        salida.WriteLine("Resultados en " + rutaSalida);
        Assert.True(pid > 0);

        // ----- criterios
        Assert.True(errores == 0, "Hubo errores en POST /api/ingest: " + string.Join(" | ", sims.SelectMany(s => s.MensajesError)));
        Assert.Equal(items, received);
        Assert.Equal(identidades, distintas);
        Assert.Equal(distintas, filas);
        Assert.Equal(reenvios, conRev);
        Assert.Equal(0, pendientes);
        Assert.Equal(0, erroresConsulta);
        Assert.All(sse, s => Assert.True(s.Batches > 0 && s.MaxHuecoS < 5.0 && s.Reconexiones == 0,
            $"SSE no continuo: {s.Resumen().ToJsonString()}"));
    }

    private static async Task<double> Medir(Func<Task<string>> peticion, Action error)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            await peticion();
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            error();
        }
        return sw.Elapsed.TotalMilliseconds;
    }

    private static double Pct(List<double> ordenada, double p) =>
        ordenada.Count == 0 ? 0 : Math.Round(ordenada[Math.Min(ordenada.Count - 1, (int)Math.Ceiling(p / 100 * ordenada.Count) - 1)], 2);

    private static JsonObject Resumen(List<double> v)
    {
        var o = v.OrderBy(x => x).ToList();
        return new JsonObject { ["n"] = o.Count, ["p50"] = Pct(o, 50), ["p95"] = Pct(o, 95), ["max"] = o.Count == 0 ? 0 : Math.Round(o[^1], 2) };
    }
}

/// <summary>Cliente de <c>/api/stream/full</c>: cuenta snapshots, batches y pings, el hueco máximo entre batches y las reconexiones.</summary>
public sealed class SseCliente
{
    public long Snapshots;
    public long Batches;
    public long Pings;
    public long Bytes;
    public long Reconexiones;
    public double MaxHuecoS;
    public volatile bool Midiendo = true;

    public async Task EjecutarAsync(int puerto, CancellationToken ct)
    {
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = Timeout.InfiniteTimeSpan };
        var ultimo = Stopwatch.StartNew();
        var primera = true;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{puerto}/api/stream/full");
                using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                resp.EnsureSuccessStatusCode();
                await using var flujo = await resp.Content.ReadAsStreamAsync(ct);
                using var lector = new StreamReader(flujo);
                if (!primera)
                {
                    Reconexiones++;
                }
                primera = false;
                string? linea;
                while ((linea = await lector.ReadLineAsync(ct)) is not null)
                {
                    Bytes += linea.Length + 1;
                    if (linea.StartsWith("event: batch", StringComparison.Ordinal))
                    {
                        Batches++;
                        if (Batches > 1 && Midiendo)
                        {
                            MaxHuecoS = Math.Max(MaxHuecoS, ultimo.Elapsed.TotalSeconds);
                        }
                        ultimo.Restart();
                    }
                    else if (linea.StartsWith("event: snapshot", StringComparison.Ordinal))
                    {
                        Snapshots++;
                    }
                    else if (linea.StartsWith(": ping", StringComparison.Ordinal))
                    {
                        Pings++;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception e) when (e is HttpRequestException or IOException)
            {
                await Task.Delay(500, CancellationToken.None);
                primera = false;
            }
        }
    }

    public JsonObject Resumen() => new()
    {
        ["snapshots"] = Snapshots, ["batches"] = Batches, ["pings"] = Pings, ["mb_recibidos"] = Math.Round(Bytes / 1048576.0, 1),
        ["max_hueco_entre_batches_s"] = Math.Round(MaxHuecoS, 2), ["reconexiones"] = Reconexiones,
    };
}
