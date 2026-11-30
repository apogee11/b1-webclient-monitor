using System.Globalization;
using System.Text.Json;
using B1Monitor.Backend.Core.Store;
using B1Monitor.Backend.Tests.Soporte;

namespace B1Monitor.Backend.Tests.Store;

/// <summary>B4: recursos del almacén (<c>put_res</c>, <c>resources_at/range/chart</c>), port de test_store.py + paridad golden.</summary>
public class RecursosTests
{
    private static readonly string Dir = Path.Combine(RutasRepo.Golden, "backend_resources");
    private const double N = AlmacenPrueba.Ahora;

    private static string F(double d) => JsonPython.ReprFloat(d);

    private static bool Put(EventStore s, string? det, double t, string sys = "{}", string svc = "{}") =>
        s.PutRes(det, JsonDocument.Parse($$"""{"t":{{F(t)}},"sys":{{sys}},"svc":{{svc}}}""").RootElement);

    private static JsonElement Json(object o) => JsonSerializer.SerializeToElement(o);

    private static JsonElement Leer(string nombre) => JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Dir, nombre))).RootElement;

    // ------------------------------------------------------------------ port de TestResourcesAndSessions (recursos)

    [Fact]
    public void ResourcesAtYHueco()
    {
        using var bd = new AlmacenPrueba();
        var s = bd.Store;
        for (var k = 0; k < 600; k += 3)
        {
            Put(s, "d", N - 3600 + k, $$"""{"cpu":{{10.0 + k % 5:0.0}}}""", """{"tcli":{"cpu":1.0,"ws":100}}""");
        }
        for (var k = 3000; k < 3600; k += 3)
        {
            Put(s, "d", N - 3600 + k, """{"cpu":50.0}""", """{"tcli":{"cpu":2.0,"ws":200}}""");
        }
        var dentro = s.ResourcesAt(N - 3600 + 300, now: N);
        Assert.Equal(false, dentro["gap"]);
        Assert.Equal("raw", dentro["tier"]);
        Assert.True((double)dentro["age_s"]! < 15);
        var hueco = s.ResourcesAt(N - 3600 + 1800, now: N);
        Assert.Equal(true, hueco["gap"]);
        Assert.Null(hueco["sample"]);
        Assert.Equal(true, s.ResourcesAt(N - 10 * 86400, now: N)["gap"]);
        var rango = s.ResourcesRange(N - 3600, N, maxPoints: 50, now: N);
        Assert.True(((List<object?>)rango["samples"]!).Count <= 55);
        Assert.Equal("raw", rango["tier"]);
        // idempotencia: reenviar la misma muestra no duplica
        var antes = bd.Escalar("SELECT COUNT(*) FROM res_samples WHERE tier=0");
        Assert.False(Put(s, "d", N - 3600 + 3000, """{"cpu":50.0}"""));
        Assert.Equal(antes, bd.Escalar("SELECT COUNT(*) FROM res_samples WHERE tier=0"));
    }

    [Fact]
    public void FilasPorMinutoDelTier1()
    {
        using var bd = new AlmacenPrueba();
        var n = ((long)(N / 60) - 30) * 60.0;
        for (var k = 0; k < 300; k += 3)
        {
            Put(bd.Store, "d", n + k + 0.5, $$"""{"cpu":{{20.0 + k % 6:0.0}},"mem_used":100,"mem_total":400,"ncpu":4}""",
                $$$"""{"tcli":{"cpu":4.0,"ws":{{{1000 + k}}},"pids":[1,2]}}""");
        }
        bd.Store.FlushRes();
        var filas = bd.Consulta("SELECT data FROM res_samples WHERE tier=1 ORDER BY ts");
        Assert.Equal(5, filas.Count);
        var s = JsonDocument.Parse((string)filas[0][0]!).RootElement;
        Assert.True(s.GetProperty("sys").TryGetProperty("cpu_max", out _));
        Assert.False(s.GetProperty("svc").GetProperty("tcli").TryGetProperty("pids", out _));
        Assert.False(s.TryGetProperty("slnodes", out _));
    }

    // ------------------------------------------------------------------ port de TestResourcesChart

    [Fact]
    public void ChartTodosLosDetectoresYFiltro()
    {
        using var bd = new AlmacenPrueba();
        for (var k = 0; k < 300; k += 10)
        {
            Put(bd.Store, "srv-a", N - 600 + k, "{}", """{"gate":{"cpu":5.0,"cpu_core":20.0,"priv":100}}""");
            Put(bd.Store, "srv-b", N - 600 + k, "{}", """{"servicelayer":{"cpu":9.0,"cpu_core":36.0,"priv":900}}""");
        }
        var r = Json(bd.Store.ResourcesChart(N - 600, N, maxPoints: 100, now: N));
        var dets = r.GetProperty("detectors").EnumerateArray().ToList();
        Assert.Equal(new[] { "srv-a", "srv-b" }, dets.Select(d => d.GetProperty("name").GetString()));   // a diferencia de range
        Assert.Equal(new[] { "gate" }, dets[0].GetProperty("svc").EnumerateObject().Select(p => p.Name));
        Assert.Equal(new[] { "servicelayer" }, dets[1].GetProperty("svc").EnumerateObject().Select(p => p.Name));
        foreach (var d in dets)
        {
            var cols = d.GetProperty("svc").EnumerateObject().First().Value;
            Assert.Equal(d.GetProperty("t").GetArrayLength(), cols.GetProperty("cpu").GetArrayLength());
            Assert.Equal(d.GetProperty("t").GetArrayLength(), cols.GetProperty("priv").GetArrayLength());
        }
        var solo = Json(bd.Store.ResourcesChart(N - 600, N, detector: "srv-b", now: N));
        Assert.Equal(new[] { "srv-b" }, solo.GetProperty("detectors").EnumerateArray().Select(d => d.GetProperty("name").GetString()));
        Assert.Equal(0, Json(bd.Store.ResourcesChart(N - 600, N, detector: "nope", now: N)).GetProperty("detectors").GetArrayLength());
    }

    [Fact]
    public void ServicioAusenteEnAlgunasMuestrasEsUnHueco()
    {
        using var bd = new AlmacenPrueba();
        Put(bd.Store, "a", N - 100, "{}", """{"tcli":{"cpu":1.0,"cpu_core":4.0,"priv":1}}""");
        Put(bd.Store, "a", N - 90);
        Put(bd.Store, "a", N - 80, "{}", """{"tcli":{"cpu":2.0,"cpu_core":8.0,"priv":2}}""");
        var d = Json(bd.Store.ResourcesChart(N - 200, N, now: N)).GetProperty("detectors")[0];
        var cpu = d.GetProperty("svc").GetProperty("tcli").GetProperty("cpu").EnumerateArray().ToList();
        Assert.Equal(3, cpu.Count);
        Assert.Equal(new[] { 1.0, 2.0 }, new[] { cpu[0].GetDouble(), cpu[2].GetDouble() });
        Assert.Equal(JsonValueKind.Null, cpu[1].ValueKind);
    }

    // ------------------------------------------------------------------ casos propios

    [Fact]
    public void MuestraSinTONoNumericaSeRechaza()
    {
        using var bd = new AlmacenPrueba();
        Assert.False(bd.Store.PutRes("a", JsonDocument.Parse("""{"sys":{"cpu":1}}""").RootElement));
        Assert.False(bd.Store.PutRes("a", JsonDocument.Parse("""{"t":"ahora"}""").RootElement));
        Assert.Equal(0, bd.Escalar("SELECT COUNT(*) FROM res_samples"));
    }

    [Fact]
    public void Tier0GuardaUnaCada10SegundosYDetectorVacioEsInterrogante()
    {
        using var bd = new AlmacenPrueba();
        Assert.True(Put(bd.Store, null, N - 100));
        Assert.False(Put(bd.Store, null, N - 95));          // < 9,5 s
        Assert.True(Put(bd.Store, null, N - 90.4));          // >= 9,5 s
        Assert.True(Put(bd.Store, "", N - 50));
        Assert.Equal(3, bd.Escalar("SELECT COUNT(*) FROM res_samples WHERE tier=0 AND detector=?", "?"));
        Assert.Equal(3, bd.Escalar("SELECT COUNT(*) FROM res_samples WHERE tier=0"));
    }

    [Fact]
    public void RetrocesoDeRelojGuardaTier0PeroNoAcumulaTier1()
    {
        using var bd = new AlmacenPrueba();
        Put(bd.Store, "a", N - 100, """{"cpu":10.0}""");
        Assert.True(Put(bd.Store, "a", N - 300, """{"cpu":90.0}"""));   // t < última: tier 0 sí
        bd.Store.FlushRes();
        var t1 = bd.Consulta("SELECT data FROM res_samples WHERE tier=1");
        Assert.Single(t1);
        Assert.Equal(10.0, JsonDocument.Parse((string)t1[0][0]!).RootElement.GetProperty("sys").GetProperty("cpu").GetDouble());
        Assert.Equal(2, bd.Escalar("SELECT COUNT(*) FROM res_samples WHERE tier=0"));
    }

    [Fact]
    public void Tier1SeEscribeAlCambiarDeMinutoSinFlush()
    {
        using var bd = new AlmacenPrueba();
        var m = ((long)(N / 60) - 10) * 60.0;
        Put(bd.Store, "a", m + 5, """{"cpu":10,"ncpu":4}""", """{"x":{"cpu":3.0,"ws":7}}""");
        Put(bd.Store, "a", m + 25, """{"cpu":20,"ncpu":5}""", """{"x":{"cpu":4.0,"ws":10}}""");
        Assert.Equal(0, bd.Escalar("SELECT COUNT(*) FROM res_samples WHERE tier=1"));   // sigue en el acumulador
        Put(bd.Store, "a", m + 65, """{"cpu":99}""");                                    // cambia de minuto -> vuelca el anterior
        var f = bd.Consulta("SELECT ts,data FROM res_samples WHERE tier=1");
        Assert.Single(f);
        Assert.Equal(m, (double)f[0][0]!);
        // enteros: media truncada; cpu: media a 2 decimales; máximos con su tipo; ws entero con su máximo
        Assert.Equal("{\"t\":" + F(m + 30) + ""","tier":1,"sys":{"cpu":15.0,"cpu_max":20,"ncpu":4},"svc":{"x":{"cpu":3.5,"cpu_max":4.0,"ws":8,"ws_max":10}}}""",
            (string)f[0][1]!);
    }

    [Fact]
    public void FlushEnDisposeYReabrirSeguimosPorLaMismaBd()
    {
        using var bd = new AlmacenPrueba();
        var m = ((long)(N / 60) - 5) * 60.0;
        Put(bd.Store, "a", m + 1, """{"cpu":1.25}""");
        Put(bd.Store, "a", m + 2, """{"cpu":2.5}""");
        Assert.Equal(0, bd.Escalar("SELECT COUNT(*) FROM res_samples WHERE tier=1"));
        bd.Reabrir();                                        // Dispose -> FlushRes
        var f = bd.Consulta("SELECT data FROM res_samples WHERE tier=1");
        Assert.Single(f);
        Assert.Equal(1.88, JsonDocument.Parse((string)f[0][0]!).RootElement.GetProperty("sys").GetProperty("cpu").GetDouble());
        // tras reabrir el acumulador está vacío: el minuto se reescribe (REPLACE), nunca se duplica la fila
        Assert.True(Put(bd.Store, "a", m + 40));
        bd.Store.FlushRes();
        Assert.Equal(1, bd.Escalar("SELECT COUNT(*) FROM res_samples WHERE tier=1 AND ts=?", m));
    }

    [Fact]
    public void VariosDetectoresRangeDevuelveElPrimeroYAtElMasReciente()
    {
        using var bd = new AlmacenPrueba();
        for (var k = 0; k < 100; k += 10)
        {
            Put(bd.Store, "z-srv", N - 200 + k, """{"cpu":1.0}""");
            Put(bd.Store, "b-srv", N - 200 + k + 4, """{"cpu":2.0}""");
        }
        var r = bd.Store.ResourcesRange(N - 300, N, now: N);
        Assert.Equal("b-srv", r["detector"]);
        var at = bd.Store.ResourcesAt(N - 200 + 20 + 1, now: N);        // z-srv 20 s (1 s), b-srv 14 s (7 s) -> z-srv es más reciente
        Assert.Equal("z-srv", at["detector"]);
        Assert.Equal(1.0, (double)at["age_s"]!);
        Assert.Equal("b-srv", bd.Store.ResourcesAt(N - 200 + 20 + 1, "b-srv", N)["detector"]);
    }

    [Fact]
    public void HuecoEnAtDevuelveLaMuestraPrevia()
    {
        using var bd = new AlmacenPrueba();
        Put(bd.Store, "a", N - 1000);
        var r = bd.Store.ResourcesAt(N - 500, now: N);
        Assert.Equal(true, r["gap"]);
        Assert.Null(r["sample"]);
        Assert.Equal(N - 1000, (double)r["sample_ts"]!);
        Assert.Equal(500.0, (double)r["age_s"]!);
        Assert.Equal("a", r["detector"]);
        Assert.Equal(new[] { "ts", "sample_ts", "age_s", "tier", "gap", "detector", "sample" }, r.Keys);
    }

    [Fact]
    public void LaMuestraSeGuardaEnAsciiEscapadoComoPython()
    {
        using var bd = new AlmacenPrueba();
        Put(bd.Store, "a", N - 10, "{}", """{"ñandú-€":{"cpu":1.5,"pids":[1]}}""");
        var raw = (string)bd.Consulta("SELECT data FROM res_samples WHERE tier=0")[0][0]!;
        Assert.Equal("{\"t\":" + F(N - 10) + ",\"sys\":{},\"svc\":{\"\\u00f1and\\u00fa-\\u20ac\":{\"cpu\":1.5}}}", raw);
    }

    [Theory]
    [InlineData(2.675, 2, 2.67)]
    [InlineData(0.125, 2, 0.12)]
    [InlineData(1.005, 2, 1.0)]
    [InlineData(1.875, 2, 1.88)]
    [InlineData(-0.001, 2, -0.0)]
    [InlineData(12.345, 1, 12.3)]
    public void RedondeoComoPython(double x, int nd, double esperado) =>
        Assert.Equal(esperado, RedondeoPython.Redondear(x, nd));

    // ------------------------------------------------------------------ paridad con Python

    [Fact]
    public void LaMismaSecuenciaDaLasMismasFilasYConsultasQuePython()
    {
        var seq = Leer("secuencia.json");
        var now = seq.GetProperty("now").GetDouble();
        using var bd = new AlmacenPrueba(now);
        var puts = Leer("resultados.json").GetProperty("puts").EnumerateArray().Select(x => x.GetBoolean()).ToList();
        var muestras = seq.GetProperty("samples").EnumerateArray().ToList();
        Assert.Equal(puts.Count, muestras.Count);
        for (var i = 0; i < muestras.Count; i++)
        {
            var det = muestras[i].GetProperty("detector");
            var nueva = bd.Store.PutRes(det.ValueKind == JsonValueKind.Null ? null : det.GetString(), muestras[i].GetProperty("sample"));
            Assert.True(puts[i] == nueva, $"put {i}: esperado {puts[i]}, obtenido {nueva}");
        }
        bd.Store.FlushRes();

        var golden = Leer("tablas.json").GetProperty("res_samples").EnumerateArray().ToList();
        var filas = bd.Consulta("SELECT tier,detector,ts,data FROM res_samples ORDER BY tier,detector,ts");
        Assert.Equal(golden.Count, filas.Count);
        for (var i = 0; i < filas.Count; i++)
        {
            var g = golden[i];
            Assert.Equal(g.GetProperty("tier").GetInt64(), (long)filas[i][0]!);
            Assert.Equal(g.GetProperty("detector").GetString(), (string)filas[i][1]!);
            Assert.Equal(g.GetProperty("ts").GetDouble(), (double)filas[i][2]!);
            var raw = (string)filas[i][3]!;
            AlmacenPrueba.AssertJsonIgual(g.GetProperty("data"), JsonDocument.Parse(raw).RootElement, $"fila {i}");
            Assert.Equal(g.GetProperty("data_raw").GetString(), raw);
        }

        var consultas = seq.GetProperty("queries").EnumerateArray().ToList();
        var esperados = Leer("resultados.json").GetProperty("queries").EnumerateArray().ToList();
        Assert.Equal(esperados.Count, consultas.Count);
        for (var i = 0; i < consultas.Count; i++)
        {
            var q = consultas[i];
            var det = q.TryGetProperty("detector", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
            Dictionary<string, object?> r = q.GetProperty("fn").GetString() switch
            {
                "at" => bd.Store.ResourcesAt(q.GetProperty("ts").GetDouble(), det, now),
                "range" => bd.Store.ResourcesRange(q.GetProperty("frm").GetDouble(), q.GetProperty("to").GetDouble(),
                    q.GetProperty("max_points").GetInt32(), det, now),
                _ => bd.Store.ResourcesChart(q.GetProperty("frm").GetDouble(), q.GetProperty("to").GetDouble(),
                    q.GetProperty("max_points").GetInt32(), det, now),
            };
            AlmacenPrueba.AssertJsonIgual(esperados[i], Json(r), $"consulta {i} ({q.GetProperty("fn").GetString()})");
            Assert.Equal(esperados[i].EnumerateObject().Select(p => p.Name), r.Keys);       // mismo orden de claves
        }
    }
}
