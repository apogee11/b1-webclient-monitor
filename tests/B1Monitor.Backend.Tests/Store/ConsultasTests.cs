using B1Monitor.Backend.Core.Store;
using B1Monitor.Contracts;
using static B1Monitor.Backend.Tests.Store.AlmacenPrueba;

namespace B1Monitor.Backend.Tests.Store;

/// <summary>B3: port de TestWindow, TestAggregatesVsEvents (lado series) y TestRetentionPurgeClear (lectura) de test_store.py.</summary>
public class ConsultasTests
{
    private static readonly int IdxStatus = SummaryKeys.Todas.ToList().IndexOf("status");
    private static readonly int IdxUrl = SummaryKeys.Todas.ToList().IndexOf("url");

    private static void Poner(AlmacenPrueba bd, IEnumerable<(Evento, string?, long?)> items)
    {
        var lote = new List<(Evento, string?, long?)>();
        foreach (var it in items)
        {
            lote.Add(it);
            if (lote.Count == 500)
            {
                bd.Store.PutMany(lote);
                lote.Clear();
            }
        }
        if (lote.Count > 0)
        {
            bd.Store.PutMany(lote);
        }
    }

    private static List<List<object?>> Items(Dictionary<string, object?> w) => (List<List<object?>>)w["items"]!;

    private static long[] Cuentas(Dictionary<string, object?> s, string clase) =>
        ((Dictionary<string, object?>)s["counts"]!).TryGetValue(clase, out var v) ? (long[])v! : throw new KeyNotFoundException(clase);

    private static long Total(Dictionary<string, object?> s, string clave) => (long)((Dictionary<string, object?>)s["totals"]!)[clave]!;

    // ------------------------------------------------------------------ TestWindow

    [Fact]
    public void LaPaginacionPorKeysetEsCompletaYOrdenada()
    {
        using var bd = new AlmacenPrueba();
        var baseTs = Ahora - 3600;
        Poner(bd, Enumerable.Range(1, 300).Select(i => (Http(i, baseTs + (i / 3) * 0.5), (string?)"d", (long?)i)));   // ts repetidos
        var vistos = new List<long>();
        string? after = null;
        while (true)
        {
            var w = bd.Store.Window(ts: Ahora, after: after, limit: 7, now: Ahora);
            vistos.AddRange(Items(w).Select(r => (long)r[0]!));
            if (!(bool)w["has_more"]!)
            {
                break;
            }
            after = (string)w["next"]!;
        }
        var esperado = bd.Consulta("SELECT id FROM events ORDER BY ts DESC, id DESC").Select(r => (long)r[0]!).ToList();
        Assert.Equal(esperado, vistos);
        vistos.Clear();                                  // y hacia delante
        after = null;
        while (true)
        {
            var w = bd.Store.Window(ts: baseTs - 1, direction: "fwd", after: after, limit: 11, now: Ahora);
            vistos.AddRange(Items(w).Select(r => (long)r[0]!));
            if (!(bool)w["has_more"]!)
            {
                break;
            }
            after = (string)w["next"]!;
        }
        esperado.Reverse();
        Assert.Equal(esperado, vistos);
    }

    [Fact]
    public void TotalYFiltros()
    {
        using var bd = new AlmacenPrueba();
        var baseTs = Ahora - 600;
        Poner(bd, Enumerable.Range(1, 100).Select(i =>
            (Http(i, baseTs + i, status: i % 5 == 0 ? 500L : 200L), (string?)"d", (long?)i)));
        var w = bd.Store.Window(ts: Ahora, limit: 5, flt: new Filters(cls: [5]), now: Ahora);
        Assert.Equal(20L, w["total"]);
        Assert.True((bool)w["total_exact"]!);
        Assert.All(Items(w), r => Assert.Equal(500L, r[IdxStatus]));
        w = bd.Store.Window(ts: Ahora, limit: 5, flt: new Filters(q: "/tcli/x/1"), now: Ahora);
        Assert.NotEmpty(Items(w));
        Assert.All(Items(w), r => Assert.Contains("/tcli/x/1", (string)r[IdxUrl]!));
    }

    [Fact]
    public void ConDatosEscasosElTrozoSeEnsancha()
    {
        using var bd = new AlmacenPrueba();
        bd.Store.PutMany([(Http(1, Ahora - 5 * 3600), "d", 1L)]);
        var w = bd.Store.Window(ts: Ahora, limit: 5, fromTs: Ahora - 86400, now: Ahora);
        Assert.Single(Items(w));
        Assert.False((bool)w["has_more"]!);
    }

    [Fact]
    public void ElPresupuestoDeEscaneoDevuelveParcialConCursor()
    {
        using var bd = new AlmacenPrueba();
        var baseTs = Ahora - 3600;
        Poner(bd, Enumerable.Range(1, 6000).Select(i => (Http(i, baseTs + i * 0.01), (string?)"d", (long?)i)));
        var w = bd.Store.Window(ts: Ahora, limit: 5, flt: new Filters(q: "no-existe-esto"), scanBudget: 1e-9, now: Ahora);
        Assert.True((bool)w["partial"]!);
        Assert.True((bool)w["has_more"]!);
        Assert.NotNull(w["next"]);
        Assert.NotNull(w["scanned_to"]);
    }

    [Fact]
    public void ElCursorNextUsaElReprDeFloatDePython()
    {
        using var bd = new AlmacenPrueba();
        bd.Store.PutMany([(Http(1, Ahora - 40.0), "d", 1L), (Http(2, Ahora - 30.5), "d", 2L), (Http(3, Ahora - 20.25), "d", 3L)]);
        var w = bd.Store.Window(ts: Ahora, limit: 2, now: Ahora);
        var ids = Items(w).Select(r => (long)r[0]!).ToList();
        Assert.Equal([3L, 2L], ids);
        Assert.Equal("1799999969.5:2", w["next"]);
    }

    [Theory]
    [InlineData("123")]
    [InlineData("abc:5")]
    [InlineData("1799999000.5:x")]
    [InlineData("1799999000.5:3.5")]
    public void UnCursorAfterInvalidoEsUnaConsultaInvalida(string after)
    {
        using var bd = new AlmacenPrueba();
        var e = Assert.Throws<ConsultaInvalidaException>(() => bd.Store.Window(ts: Ahora, after: after, now: Ahora));
        Assert.Equal("invalid 'after' cursor (expected '<ts>:<id>')", e.Message);
    }

    [Fact]
    public void LosLimitesSeAcotan()
    {
        using var bd = new AlmacenPrueba();
        Poner(bd, Enumerable.Range(1, 800).Select(i => (Http(i, Ahora - 100 - i * 0.01), (string?)"d", (long?)i)));
        Assert.Equal(700, Items(bd.Store.Window(ts: Ahora, limit: 99999, now: Ahora)).Count);
        Assert.Single(Items(bd.Store.Window(ts: Ahora, limit: -3, now: Ahora)));
        Assert.Equal(50, Items(bd.Store.Window(ts: Ahora, limit: 0, now: Ahora)).Count);
        var min = bd.Store.Window(ts: Ahora, limit: 2, cols: "min", now: Ahora);
        Assert.Equal(new[] { "id", "ts", "te", "service", "kind", "status", "dur" }, (string[])min["schema"]!);
        Assert.All(Items(min), r => Assert.Equal(7, r.Count));
    }

    // ------------------------------------------------------------------ TestAggregatesVsEvents (series)

    [Fact]
    public void LosConteosDeLaSerieSonExactosYElP95Cercano()
    {
        using var bd = new AlmacenPrueba();
        var rnd = new Random(5);
        var baseTs = Math.Floor(Ahora / 3600) * 3600 - 3 * 3600;
        string[] servicios = ["tcli", "servicelayer", "gate"];
        var items = new List<(Evento, string?, long?)>();
        for (var i = 0; i < 30000; i++)
        {
            var ts = baseTs + rnd.NextDouble() * 2.5 * 3600;
            var r = rnd.NextDouble();
            long status = r < .9 ? 200 : r < .95 ? 404 : r < .98 ? 500 : 304;
            var dur = Math.Exp(4.2 + 0.9 * Normal(rnd));
            items.Add((Http(i + 1, ts, servicios[rnd.Next(3)], status, dur), "d", i + 1));
        }
        Poner(bd, items);
        var frm = baseTs;
        var to = baseTs + 3 * 3600;
        var a = bd.Store.Series(frm, to, res: "60", now: Ahora);          // ventana larga + res 60 -> agg60
        Assert.Equal("agg60", a["source"]);
        var t0 = (long)a["t0"]!;
        foreach (var f in bd.Consulta("SELECT CAST(ts/60 AS INTEGER), cls, COUNT(*) FROM events GROUP BY 1,2"))
        {
            Assert.Equal((long)f[2]!, Cuentas(a, f[1]!.ToString()!)[((long)f[0]! * 60 - t0) / 60]);
        }
        Assert.Equal(30000L, Total(a, "all"));
        var a10 = bd.Store.Series(frm, to, res: "600", now: Ahora);
        var e = bd.Store.Series(frm, to, res: "600", flt: new Filters(q: "/tcli/x/"), now: Ahora);      // fuerza events
        Assert.Equal("events", e["source"]);
        var p95a = (double?[])a10["p95"]!;
        var peor = 0.0;
        for (var pa = 0; pa < (int)(long)a10["n"]!; pa++)
        {
            var durs = bd.Consulta("SELECT dur FROM events WHERE ts>=? AND ts<? AND kind='http' AND dur IS NOT NULL",
                (double)(t0 + pa * 600), (double)(t0 + (pa + 1) * 600)).Select(f => (double)f[0]!).ToList();
            if (durs.Count < 200)
            {
                continue;
            }
            var ex = UtilAlmacen.P95Exacto(durs)!.Value;
            peor = Math.Max(peor, Math.Abs(p95a[pa]!.Value - ex) / ex);
        }
        Assert.True(peor < 0.05, $"error relativo del p95: {peor}");
    }

    private static double Normal(Random rnd) =>
        Math.Sqrt(-2.0 * Math.Log(1.0 - rnd.NextDouble())) * Math.Cos(2.0 * Math.PI * rnd.NextDouble());

    [Fact]
    public void LosFiltrosDanLoMismoPorAgregadosYPorEventos()
    {
        using var bd = new AlmacenPrueba();
        var baseTs = Math.Floor(Ahora / 60) * 60 - 7200;
        Poner(bd, Enumerable.Range(0, 2000).Select(i =>
            (Http(i + 1, baseTs + i * 2, i % 2 == 1 ? "servicelayer" : "tcli", i % 7 == 0 ? 500L : 200L), (string?)"d", (long?)(i + 1))));
        var flt = new Filters(services: ["servicelayer"], cls: [5, 4, 0]);
        var agg = bd.Store.Series(baseTs, baseTs + 7200, res: "60", flt: flt, now: Ahora);
        var exacto = bd.Escalar("SELECT COUNT(*) FROM events WHERE service='servicelayer' AND cls IN (4,5,0)");
        Assert.Equal("agg60", agg["source"]);
        Assert.Equal(exacto, Total(agg, "all"));
    }

    [Fact]
    public void SiElTier60HaCaducadoSeSubeAlSiguiente()
    {
        using var bd = new AlmacenPrueba();
        var viejo = Ahora - 3 * 86400;
        Poner(bd, Enumerable.Range(1, 399).Select(i => (Http(i, viejo + i * 20), (string?)"d", (long?)i)));
        var s = bd.Store.Series(viejo, viejo + 8000, res: "60", now: Ahora);       // agg60 solo 24 h -> sube a 600
        Assert.True((long)s["res"]! >= 600);
        Assert.Equal(399L, Total(s, "all"));
    }

    [Fact]
    public void LaSerieTieneLasClavesYTiposDelPython()
    {
        using var bd = new AlmacenPrueba();
        bd.Store.PutMany([(Http(1, Ahora - 100), "d", 1L)]);
        var s = bd.Store.Series(Ahora - 900, null, now: Ahora);
        Assert.Equal(new[]
        {
            "from", "to", "res", "requested_res", "n", "t0", "step", "counts", "p95", "totals", "source", "exact",
            "p95_exact", "p95_available", "truncated", "partial_last", "retention_from", "live_edge", "elapsed_ms",
        }, s.Keys);
        Assert.Equal(new[] { "2", "3", "4", "5", "0" }, ((Dictionary<string, object?>)s["counts"]!).Keys);
        Assert.Equal(new[] { "2", "3", "4", "5", "0", "all" }, ((Dictionary<string, object?>)s["totals"]!).Keys);
        Assert.Equal("auto", s["requested_res"]);
        Assert.IsType<long>(s["res"]);
        Assert.IsType<long>(s["t0"]);
        Assert.IsType<double>(s["from"]);
        Assert.IsType<long>(s["elapsed_ms"]);
        Assert.Equal(Ahora - 7 * 86400, s["retention_from"]);
    }

    [Fact]
    public void SerieConParametrosInvalidosEsUnaConsultaInvalida()
    {
        using var bd = new AlmacenPrueba();
        Assert.Equal("'to' must be greater than 'from'",
            Assert.Throws<ConsultaInvalidaException>(() => bd.Store.Series(Ahora, Ahora - 5, now: Ahora)).Message);
        Assert.Equal("invalid res",
            Assert.Throws<ConsultaInvalidaException>(() => bd.Store.Series(Ahora - 3600, Ahora, res: "0", now: Ahora)).Message);
        Assert.Equal("too many points; increase res",
            Assert.Throws<ConsultaInvalidaException>(() => bd.Store.Series(Ahora - 3600, Ahora + 1e9, now: Ahora)).Message);
        Assert.Equal("invalid literal for int() with base 10: 'abc'",
            Assert.Throws<ConsultaInvalidaException>(() => bd.Store.Series(Ahora - 3600, Ahora, res: "abc", now: Ahora)).Message);
    }

    // ------------------------------------------------------------------ TestRetentionPurgeClear (lectura)

    [Fact]
    public void ElSueloDeRetencionRecortaLasLecturasAunqueNoSeHayaBorrado()
    {
        using var bd = new AlmacenPrueba();
        var viejo = Ahora - 6 * 86400;
        Poner(bd, Enumerable.Range(1, 12000).Select(i => (Http(i, viejo + i), (string?)"d", (long?)i)));
        Poner(bd, Enumerable.Range(1, 200).Select(i => (Http(100000 + i, Ahora - 100 + i * 0.001), (string?)"d", (long?)(100000 + i))));
        bd.Store.SetRetention(2 * 3600);                     // baja la retención 7 d -> 2 h
        var s = bd.Store.Series(viejo, Ahora, res: "3600", now: Ahora);
        Assert.True((bool)s["clamped_from"]!);
        Assert.Equal(200L, Total(s, "all"));                 // el suelo recorta aunque aún no se haya borrado
        var w = bd.Store.Window(ts: Ahora, limit: 700, fromTs: viejo, now: Ahora);
        Assert.Equal(200, Items(w).Count);
        Assert.Equal(Ahora - 7200, w["retention_from"]);
    }

    // ------------------------------------------------------------------ Filters

    private static Dictionary<string, string[]> Qs(params (string, string[])[] kv) => kv.ToDictionary(x => x.Item1, x => x.Item2);

    [Fact]
    public void DesdeQsUsaLaPrimeraOcurrenciaNoVaciaComoParseQs()
    {
        var f = Filters.DesdeQs(Qs(("service", ["", "tcli, gate ,,"]), ("q", ["x", "y"]), ("trace", [""]), ("sess", ["S1"])));
        Assert.Equal(new[] { "tcli", "gate" }, f.Services);
        Assert.Equal("x", f.Q);
        Assert.Null(f.Trace);
        Assert.Equal("S1", f.Sess);
        Assert.Null(f.Cls);
        Assert.Null(f.Kinds);
        Assert.False(f.Aggregable);
        Assert.True(Filters.DesdeQs(Qs()).Aggregable);
    }

    [Theory]
    [InlineData("500,503,404", "", new[] { 4, 5 })]
    [InlineData("2,4", "", new[] { 2, 4 })]
    [InlineData("abc", "", new int[0])]
    [InlineData("0,304,600,1,-3", "", new[] { 0, 3 })]
    [InlineData("200,404", "1", new[] { 4 })]
    [InlineData("200", "true", new int[0])]
    [InlineData("", "1", new[] { 0, 4, 5 })]
    [InlineData("", "0", null)]
    [InlineData(",", "", null)]
    public void DesdeQsConvierteStatusYErrEnClases(string status, string err, int[]? esperado)
    {
        var f = Filters.DesdeQs(Qs(("status", [status]), ("err", [err])));
        if (esperado is null)
        {
            Assert.Null(f.Cls);
        }
        else
        {
            Assert.Equal(esperado, f.Cls);
        }
    }

    [Fact]
    public void EventsWhereEscapaElLikeYMantieneElOrden()
    {
        var f = new Filters(services: ["a", "b"], cls: [5, 2], kinds: ["http"], q: "50%_a\\b", trace: "t", sess: "s");
        var (w, a) = f.EventsWhere();
        Assert.Equal(["service IN (?,?)", "cls IN (?,?)", "kind IN (?)", "url LIKE ? ESCAPE '\\'", "trace=?", "sess=?"], w);
        Assert.Equal(["a", "b", 2L, 5L, "http", "%50\\%\\_a\\\\b%", "t", "s"], a);
        var (wa, aa) = f.AggWhere(conKind: false);
        Assert.Equal(["service IN (?,?)", "cls IN (?,?)"], wa);
        Assert.Equal(4, aa.Count);
        Assert.Equal(["0"], new Filters(cls: []).EventsWhere().W);
    }

    // ------------------------------------------------------------------ query_range / timeline

    [Fact]
    public void QueryRangePaginaFiltraYRecortaPorElSuelo()
    {
        using var bd = new AlmacenPrueba();
        Poner(bd, Enumerable.Range(1, 60).Select(i =>
            (Http(i, Ahora - 1000 + i, i % 3 == 0 ? "gate" : "tcli", i % 4 == 0 ? 404L : 200L), (string?)"d", (long?)i)));
        bd.Store.PutMany([(Http(99, Ahora - 20 * 86400), "d", 99L)]);                       // por debajo del suelo: no se ve
        var r = bd.Store.QueryRange(page: 2, pageSize: 10, order: "DESC");
        Assert.Equal(new[] { "page", "page_size", "total", "total_exact", "total_pages", "items" }, r.Keys);
        Assert.Equal(60L, r["total"]);
        Assert.Equal(6L, r["total_pages"]);
        var items = (List<Evento>)r["items"]!;
        Assert.Equal(10, items.Count);
        Assert.True(items[0].Real("ts") > items[^1].Real("ts"));
        var g = bd.Store.QueryRange(service: "gate", status: 404);
        var gi = (List<Evento>)g["items"]!;
        Assert.Equal(5, gi.Count);
        Assert.All(gi, e => Assert.Equal(("gate", 404L), (e.Service, e.Entero("status"))));
        Assert.Equal(5L, bd.Store.QueryRange(status: 404, pageSize: 5)["page_size"]);
        Assert.Equal(15L, bd.Store.QueryRange(status: 4)["total"]);
        Assert.Equal(0L, bd.Store.QueryRange(status: 500)["total"]);
        Assert.Equal(1L, bd.Store.QueryRange(status: 500)["total_pages"]);
    }

    [Fact]
    public void TimelineAgrupaPorCuboYServicio()
    {
        using var bd = new AlmacenPrueba();
        var t = Math.Floor(Ahora / 600) * 600 - 1200;
        Poner(bd, Enumerable.Range(1, 30).Select(i =>
            (Http(i, t + i * 40, i % 2 == 0 ? "gate" : "tcli"), (string?)"d", (long?)i)));
        var tl = bd.Store.TimelineBuckets(t, t + 1200, 600);
        Assert.Equal(2, tl.Count);
        Assert.Equal(new[] { "bucket_start", "count", "by_service" }, tl[0].Keys);
        Assert.Equal(29L, tl.Sum(b => (long)b["count"]!));
        Assert.Equal((long)t, tl[0]["bucket_start"]);
        Assert.Empty(bd.Store.TimelineBuckets(Ahora, Ahora - 1));
        var ev = bd.Store.TimelineBuckets(t, t + 1200, 7);                         // sin agregado: por events
        Assert.Equal(30L, ev.Sum(b => (long)b["count"]!));        // aquí el límite superior es inclusivo
    }
}
