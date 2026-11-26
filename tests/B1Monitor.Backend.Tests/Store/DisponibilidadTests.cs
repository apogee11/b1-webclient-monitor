using System.Text.Json;
using B1Monitor.Backend.Core.Store;
using B1Monitor.Backend.Tests.Soporte;
using B1Monitor.Contracts;

namespace B1Monitor.Backend.Tests.Store;

/// <summary>B5: disponibilidad (caídas de servicios). Port de <c>TestAvailability</c> más casos propios y paridad golden.</summary>
public class DisponibilidadTests
{
    private static readonly double N = AlmacenPrueba.Ahora;

    private static JsonElement Snap(double t, params (string K, bool Up)[] ups)
    {
        var targets = ups.Select(u => $"{{\"k\":\"{u.K}\",\"svc\":\"{u.K.Split(':')[0]}\",\"label\":\"{u.K}\",\"up\":{(u.Up ? "true" : "false")},\"since\":{J(t)}}}");
        return Json($"{{\"t\":{J(t)},\"targets\":[{string.Join(",", targets)}]}}");
    }

    private static string J(double d) => d.ToString("R", System.Globalization.CultureInfo.InvariantCulture);

    private static JsonElement Json(string s) => JsonDocument.Parse(s).RootElement.Clone();

    private static List<Dictionary<string, object?>> Ivs(Dictionary<string, object?> r) =>
        ((List<object?>)r["intervals"]!).Cast<Dictionary<string, object?>>().ToList();

    private static double? T1(Dictionary<string, object?> iv) => iv["t1"] as double?;

    [Fact]
    public void LaCaidaSeAbreYSeCierra()
    {
        using var bd = new AlmacenPrueba();
        var s = bd.Store;
        const string k = "servicelayer:50003";
        s.AvailApply("d1", Snap(N - 20, (k, true)));
        s.AvailApply("d1", Snap(N - 15, (k, false)));
        Assert.Equal(0, s.AvailApply("d1", Snap(N - 15, (k, false))));      // repetido: se ignora
        s.AvailApply("d1", Snap(N - 10, (k, false)));
        var r = Ivs(s.AvailRange(N - 200, N, N));
        Assert.Single(r);
        Assert.Equal((k, "down", (double?)null), ((string)r[0]["k"]!, (string)r[0]["state"]!, T1(r[0])));
        s.AvailApply("d1", Snap(N - 5, (k, true)));
        r = Ivs(s.AvailRange(N - 200, N, N));
        Assert.Single(r);
        Assert.Equal(N - 5, T1(r[0]));
    }

    [Fact]
    public void UnHuecoEsNodataNoCaida()
    {
        using var bd = new AlmacenPrueba();
        var s = bd.Store;
        s.AvailApply("d1", Snap(N - 300, ("sld:40000", false)));
        s.AvailApply("d1", Snap(N - 100, ("sld:40000", true)));             // 200 s de silencio
        var r = Ivs(s.AvailRange(N - 400, N - 95, N - 95)).ToDictionary(x => (string)x["state"]!);
        Assert.Equal(N - 300, T1(r["down"]));
        Assert.Equal((N - 300, (double?)(N - 100)), ((double)r["nodata"]["t0"]!, T1(r["nodata"])));
    }

    [Fact]
    public void UnDetectorCalladoAhoraEsNodata()
    {
        using var bd = new AlmacenPrueba();
        bd.Store.AvailApply("d1", Snap(N - 200, ("sld:40000", false)));
        var r = Ivs(bd.Store.AvailRange(N - 400, N, N));
        Assert.Equal(2, r.Count);
        Assert.Equal(N - 200, T1(r.Single(x => (string)x["state"]! == "down")));
        var nd = r.Single(x => (string)x["state"]! == "nodata");
        Assert.Null(nd["t1"]);
        Assert.Equal(("*", "", "Sin datos", N - 200), ((string)nd["k"]!, (string)nd["svc"]!, (string)nd["label"]!, (double)nd["t0"]!));
    }

    [Fact]
    public void UnaCaidaAbiertaSobreviveAlReinicio()
    {
        using var bd = new AlmacenPrueba();
        bd.Store.AvailApply("d1", Snap(N - 20, ("tcli:9902", false)));
        bd.Reabrir();
        bd.Store.AvailApply("d1", Snap(N - 10, ("tcli:9902", true)));
        var r = Ivs(bd.Store.AvailRange(N - 100, N, N));
        Assert.Single(r);
        Assert.Equal(("down", (double?)(N - 10)), ((string)r[0]["state"]!, T1(r[0])));
    }

    [Fact]
    public void ElReinicioRecargaAvailLastYDetectaElHueco()
    {
        using var bd = new AlmacenPrueba();
        bd.Store.AvailApply("d1", Snap(N - 300, ("a:1", false)));
        Assert.Equal("1799999700.0", bd.Consulta("SELECT v FROM meta WHERE k='avail_last:d1'")[0][0]);
        bd.Reabrir();
        Assert.Equal(2, bd.Store.AvailApply("d1", Snap(N - 100, ("a:1", false))));   // nodata + nueva caída
        var r = Ivs(bd.Store.AvailRange(N - 400, N - 95, N - 95));
        Assert.Contains(r, x => (string)x["state"]! == "nodata" && (double)x["t0"]! == N - 300 && T1(x) == N - 100);
        Assert.Equal(2, r.Count(x => (string)x["state"]! == "down"));
        Assert.Equal(1, r.Count(x => (string)x["state"]! == "down" && T1(x) == N - 300));
    }

    [Fact]
    public void UnDetectorCalladoQuedaEnLaListaAunSinIntervalosEnElRango()
    {
        using var bd = new AlmacenPrueba();
        bd.Store.AvailApply("zeta", Snap(N - 500, ("a:1", true)));
        bd.Store.AvailApply("alfa", Snap(N - 5, ("a:1", false)));
        var r = bd.Store.AvailRange(N - 10, N, N);
        Assert.Equal(new[] { "alfa", "zeta" }, ((List<object?>)r["detectors"]!).Cast<string>());
        var ivs = Ivs(r);
        Assert.Contains(ivs, x => (string)x["detector"]! == "zeta" && (string)x["state"]! == "nodata" && x["t1"] is null);
        Assert.Contains(ivs, x => (string)x["detector"]! == "alfa" && (string)x["state"]! == "down" && x["t1"] is null);
        Assert.Equal(new[] { "intervals", "detectors", "from", "to", "now" }, r.Keys);
    }

    [Fact]
    public void ElObjetivoQueYaNoSeVigilaCierraLaCaida()
    {
        using var bd = new AlmacenPrueba();
        bd.Store.AvailApply("d", Snap(N - 20, ("a:1", false), ("b:2", false)));
        Assert.Equal(1, bd.Store.AvailApply("d", Snap(N - 10, ("b:2", false))));
        var r = Ivs(bd.Store.AvailRange(N - 100, N, N));
        Assert.Equal(N - 10, T1(r.Single(x => (string)x["k"]! == "a:1")));
        Assert.Null(T1(r.Single(x => (string)x["k"]! == "b:2")));
    }

    [Fact]
    public void ElMetaSeGuardaComoMuchoCadaDiezSegundos()
    {
        using var bd = new AlmacenPrueba();
        bd.Store.AvailApply("d", Snap(N - 100, ("a:1", true)));
        bd.Store.AvailApply("d", Snap(N - 95, ("a:1", true)));
        bd.Store.AvailApply("d", Snap(N - 91, ("a:1", true)));
        Assert.Equal("1799999900.0", bd.Consulta("SELECT v FROM meta WHERE k='avail_last:d'")[0][0]);
        bd.Store.AvailApply("d", Snap(N - 90, ("a:1", true)));
        Assert.Equal("1799999910.0", bd.Consulta("SELECT v FROM meta WHERE k='avail_last:d'")[0][0]);
    }

    [Fact]
    public void LosDatosSuciosNoRompenNiCambianNada()
    {
        using var bd = new AlmacenPrueba();
        var s = bd.Store;
        foreach (var malo in new[] { "null", "[1]", "{}", "{\"t\":\"1\"}", "{\"t\":null,\"targets\":[]}", "5" })
        {
            Assert.Equal(0, s.AvailApply("d", Json(malo)));
        }
        Assert.Equal(0, s.AvailApply("d", (AvailSnapshot?)null));
        Assert.Equal(0, bd.Escalar("SELECT COUNT(*) FROM avail_iv"));
        Assert.Empty(bd.Consulta("SELECT * FROM meta WHERE k LIKE 'avail_last:%'"));
        // targets: no array, elementos que no son objeto, sin k, k vacío o no texto, up ni true ni false
        var sucio = Json($"{{\"t\":{J(N)},\"targets\":[1,\"x\",null,[2],{{\"up\":false}},{{\"k\":\"\",\"up\":false}},{{\"k\":null,\"up\":false}}," +
                         "{\"k\":\"a:1\",\"up\":\"false\"},{\"k\":\"b:2\",\"up\":null},{\"k\":\"c:3\"},{\"k\":\"d:4\",\"up\":0}]}");
        Assert.Equal(0, s.AvailApply("d", sucio));
        Assert.Equal(0, s.AvailApply("e", Json($"{{\"t\":{J(N + 1)},\"targets\":{{\"a\":1}}}}")));
        Assert.Equal(0, s.AvailApply("e", Json($"{{\"t\":{J(N + 2)},\"targets\":\"abc\"}}")));
        Assert.Equal(0, bd.Escalar("SELECT COUNT(*) FROM avail_iv"));
        // svc y label se convierten a texto como str() de Python, con «o k» si es falso
        var ok = Json($"{{\"t\":{J(N + 3)},\"targets\":[{{\"k\":\"a:1\",\"up\":false,\"svc\":7,\"label\":0}}," +
                      "{\"k\":\"b:2\",\"up\":false,\"svc\":null,\"label\":true},{\"k\":\"c:3\",\"up\":false,\"svc\":1.5,\"label\":\"\"}]}");
        Assert.Equal(3, s.AvailApply("d", ok));
        var f = bd.Consulta("SELECT k,svc,label,t0 FROM avail_iv ORDER BY id");
        Assert.Equal(new object?[] { "a:1", "7", "a:1", N + 3 }, f[0]);
        Assert.Equal(new object?[] { "b:2", "", "True", N + 3 }, f[1]);
        Assert.Equal(new object?[] { "c:3", "1.5", "c:3", N + 3 }, f[2]);
    }

    [Fact]
    public void SinceSoloValeSiEsNumericoYNoFuturo()
    {
        using var bd = new AlmacenPrueba();
        var t = N;
        string Obj(string k, string since) => $"{{\"k\":\"{k}\",\"up\":false,\"since\":{since}}}";
        var snap = Json($"{{\"t\":{J(t)},\"targets\":[{Obj("a", J(t - 7))},{Obj("b", "\"x\"")},{Obj("c", J(t + 1))},{Obj("d", J(t))},{Obj("e", "true")},{Obj("f", "null")}]}}");
        Assert.Equal(6, bd.Store.AvailApply("d", snap));
        var t0 = bd.Consulta("SELECT k,t0 FROM avail_iv ORDER BY id").ToDictionary(f => (string)f[0]!, f => (double)f[1]!);
        Assert.Equal(new Dictionary<string, double> { ["a"] = t - 7, ["b"] = t, ["c"] = t, ["d"] = t, ["e"] = 1.0, ["f"] = t }, t0);
    }

    [Fact]
    public void VariosDetectoresSonIndependientes()
    {
        using var bd = new AlmacenPrueba();
        var s = bd.Store;
        s.AvailApply("d1", Snap(N - 50, ("x:1", false)));
        s.AvailApply("d2", Snap(N - 50, ("x:1", false)));
        s.AvailApply("d1", Snap(N - 40, ("x:1", true)));          // solo cierra la de d1
        var r = Ivs(s.AvailRange(N - 100, N, N - 30));
        Assert.Equal(N - 40, T1(r.Single(x => (string)x["detector"]! == "d1")));
        Assert.Null(T1(r.Single(x => (string)x["detector"]! == "d2")));
    }

    [Fact]
    public void AvailSnapshotTipadoEquivaleAlJson()
    {
        using var bd = new AlmacenPrueba();
        var snap = new AvailSnapshot
        {
            T = N - 10, Interval = 5, Targets = { new AvailTarget { K = "tcli:9902", Svc = "tcli", Port = 9902, Label = "tcli 9902", Up = false, Since = N - 12 } },
        };
        Assert.Equal(1, bd.Store.AvailApply("d", snap));
        Assert.Equal(new object?[] { "tcli:9902", "tcli", "tcli 9902", N - 12 }, bd.Consulta("SELECT k,svc,label,t0 FROM avail_iv")[0]);
    }

    // ------------------------------------------------------------------ paridad con eventstore.py

    private static readonly string Dir = Path.Combine(RutasRepo.Golden, "backend_avail");

    private static JsonElement Leer(string nombre) => JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Dir, nombre))).RootElement;

    [Fact]
    public void LaMismaSecuenciaDaLosMismosCambiosTablasYRangos()
    {
        var seq = Leer("secuencia.json");
        var res = Leer("resultados.json");
        var tablas = Leer("tablas.json");
        using var bd = new AlmacenPrueba(seq.GetProperty("now").GetDouble());
        var esperados = res.GetProperty("changes").EnumerateArray().Select(x => x.GetInt32()).ToList();
        var snaps = seq.GetProperty("snapshots").EnumerateArray().ToList();
        Assert.Equal(esperados.Count, snaps.Count);
        for (var i = 0; i < snaps.Count; i++)
        {
            var got = bd.Store.AvailApply(snaps[i].GetProperty("detector").GetString()!, snaps[i].GetProperty("snap"));
            Assert.True(esperados[i] == got, $"snapshot {i}: cambios {esperados[i]} frente a {got}");
        }
        var rangos = seq.GetProperty("ranges").EnumerateArray().ToList();
        var rEsp = res.GetProperty("ranges").EnumerateArray().ToList();
        for (var i = 0; i < rangos.Count; i++)
        {
            var a = rangos[i];
            var obtenido = bd.Store.AvailRange(a[0].GetDouble(), a[1].GetDouble(), a[2].GetDouble());
            AlmacenPrueba.AssertJsonIgual(rEsp[i], JsonSerializer.SerializeToElement(obtenido), $"rango{i}");
            Assert.Equal(new[] { "intervals", "detectors", "from", "to", "now" }, obtenido.Keys);
        }
        Assert.Contains(rEsp, r => r.GetProperty("intervals").EnumerateArray().Any(x => x.GetProperty("state").GetString() == "nodata"
                                                                                       && x.GetProperty("t1").ValueKind == JsonValueKind.Null));
        // tablas y meta
        bd.Store.Dispose();
        var filas = bd.Consulta("SELECT id,detector,k,svc,label,state,t0,t1 FROM avail_iv ORDER BY id");
        var esp = tablas.GetProperty("avail_iv").EnumerateArray().ToList();
        Assert.Equal(esp.Count, filas.Count);
        for (var i = 0; i < esp.Count; i++)
        {
            var fila = new System.Text.Json.Nodes.JsonArray(filas[i].Select(v => v switch
            {
                null => null,
                long l => System.Text.Json.Nodes.JsonValue.Create(l),
                double d => System.Text.Json.Nodes.JsonValue.Create(d),
                _ => System.Text.Json.Nodes.JsonValue.Create((string)v),
            }).ToArray());
            AlmacenPrueba.AssertJsonIgual(esp[i], JsonSerializer.SerializeToElement(fila), $"avail_iv[{i}]");
        }
        var meta = bd.Consulta("SELECT k,v FROM meta WHERE k LIKE 'avail_last:%' ORDER BY k").ToDictionary(f => (string)f[0]!, f => (string)f[1]!);
        var metaEsp = tablas.GetProperty("meta").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!);
        Assert.Equal(metaEsp.OrderBy(p => p.Key, StringComparer.Ordinal), meta.OrderBy(p => p.Key, StringComparer.Ordinal));
    }
}
