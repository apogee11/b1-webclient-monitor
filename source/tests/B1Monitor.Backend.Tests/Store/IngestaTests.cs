using B1Monitor.Backend.Core.Store;
using B1Monitor.Contracts;
using Microsoft.Data.Sqlite;
using static B1Monitor.Backend.Tests.Store.AlmacenPrueba;

namespace B1Monitor.Backend.Tests.Store;

/// <summary>B2: port de TestIdentityAndIdempotence, TestAggregatesVsEvents (a nivel de tablas) y TestSecrets de test_store.py.</summary>
public class IngestaTests
{
    private static List<ResultadoPut> Poner(AlmacenPrueba bd, Evento ev, string? det, long? lid) =>
        bd.Store.PutMany(new[] { (ev, det, lid) });

    [Fact]
    public void IdentidadDeduplicaYActualiza()
    {
        using var bd = new AlmacenPrueba();
        var t = Ahora - 100;
        var r1 = Poner(bd, Http(1, t, state: "pending"), "d1", 1);
        Assert.Equal(EstadoPut.Nuevo, r1[0].Estado);
        // reenvío idéntico: ni fila nueva ni rev nueva
        var r2 = Poner(bd, Http(1, t, state: "pending"), "d1", 1);
        Assert.Equal(new ResultadoPut(r1[0].Id, r1[0].Rev, EstadoPut.Duplicado), r2[0]);
        // pasa de pending a done: misma fila, rev+1, el agregado se MUEVE de «sin respuesta» a 2xx
        var r3 = Poner(bd, Http(1, t, state: "done", status: 200L, dur: 33.0), "d1", 1);
        Assert.Equal(new ResultadoPut(r1[0].Id, 2, EstadoPut.Actualizado), r3[0]);
        Assert.Equal(1, bd.Escalar("SELECT COUNT(*) FROM events"));
        var agg = bd.Consulta("SELECT cls, SUM(n) FROM agg_n60 GROUP BY cls")
            .Where(f => (long)f[1]! != 0).ToDictionary(f => (long)f[0]!, f => (long)f[1]!);
        Assert.Equal(new Dictionary<long, long> { [2] = 1 }, agg);
        Assert.Equal(1, bd.Escalar("SELECT SUM(n) FROM agg_h60"));
        // reenviar el lote ya final otra vez sigue sin sumar
        Poner(bd, Http(1, t, state: "done", status: 200L, dur: 33.0), "d1", 1);
        Assert.Equal(1, bd.Escalar("SELECT SUM(n) FROM agg_n3600"));
    }

    [Fact]
    public void LosIdsGlobalesSonUnicosEntreDetectores()
    {
        using var bd = new AlmacenPrueba();
        var t = Ahora - 50;
        var a = Poner(bd, Http(7, t), "det-a", 7)[0].Id;
        var b = Poner(bd, Http(7, t), "det-b", 7)[0].Id;
        Assert.NotEqual(a, b);
        Assert.Equal(2, bd.Escalar("SELECT COUNT(*) FROM events"));
    }

    [Fact]
    public void SinIdentidadSiempreEsFilaNueva()
    {
        using var bd = new AlmacenPrueba();
        var ev = Http(1, Ahora - 10);
        var ids = new[] { bd.Store.Put(ev), bd.Store.Put(ev) };
        Assert.NotEqual(ids[0], ids[1]);
        Assert.Equal(2, bd.Escalar("SELECT COUNT(*) FROM events"));
    }

    [Fact]
    public void PutTomaLaIdentidadDeLosCamposInternosDelEvento()
    {
        using var bd = new AlmacenPrueba();
        var ev = Http(3, Ahora - 10);
        ev["_detector"] = "det-x";
        ev["_local_id"] = 3L;
        var id = bd.Store.Put(ev);
        Assert.Equal(id, bd.Store.Put(ev));          // misma identidad: segundo envío es duplicado
        Assert.Equal(1, bd.Escalar("SELECT COUNT(*) FROM events"));
        Assert.Equal("det-x", bd.Consulta("SELECT detector FROM events")[0][0]);
    }

    [Fact]
    public void UnaActualizacionRestaLosAgregadosDelEventoViejo()
    {
        using var bd = new AlmacenPrueba();
        var t = Ahora - 100;
        Poner(bd, Http(1, t, status: 500L, dur: 10.0), "d", 1);
        Poner(bd, Http(1, t + 3600 - 200, status: 200L, dur: 20.0), "d", 1);       // cambia de cubo y de clase
        Assert.Equal(1, bd.Escalar("SELECT SUM(n) FROM agg_n60"));
        Assert.Equal(0, bd.Escalar("SELECT COUNT(*) FROM agg_n60 WHERE cls=5 AND n<>0"));
        Assert.Equal(1, bd.Escalar("SELECT SUM(n) FROM agg_h60"));
        Assert.Equal(20.0, (double)bd.Consulta("SELECT SUM(sum_dur) FROM agg_n3600")[0][0]!, 9);
    }

    [Fact]
    public void ElMismoEventoDosVecesEnUnLoteSeActualizaDentroDeLaTransaccion()
    {
        using var bd = new AlmacenPrueba();
        var t = Ahora - 30;
        var r = bd.Store.PutMany(new[]
        {
            (Http(1, t, state: "pending"), (string?)"d", (long?)1),
            (Http(1, t, status: 200L, dur: 12.5), "d", 1),
            (Http(1, t, status: 200L, dur: 12.5), "d", 1),
        });
        Assert.Equal(new[] { EstadoPut.Nuevo, EstadoPut.Actualizado, EstadoPut.Duplicado }, r.Select(x => x.Estado));
        Assert.Equal(new long[] { 1, 2, 2 }, r.Select(x => x.Rev));
        Assert.Equal(1, bd.Escalar("SELECT SUM(n) FROM agg_n60"));
    }

    [Fact]
    public void UnLoteQueFallaNoDejaNadaAMedias()
    {
        using var bd = new AlmacenPrueba();
        var malo = Http(2, Ahora - 5);
        malo["port"] = new object();         // tipo no serializable: revienta al codificar `data`
        Assert.Throws<NotSupportedException>(() => bd.Store.PutMany(new[]
        {
            (Http(1, Ahora - 5), (string?)"d", (long?)1), (malo, "d", 2),
        }));
        Assert.Equal(0, bd.Escalar("SELECT COUNT(*) FROM events"));
        Assert.Single(Poner(bd, Http(1, Ahora - 5), "d", 1));               // y el almacén sigue usable
    }

    [Fact]
    public void AbreUnaBdYaExistenteConLosMismosDatos()
    {
        using var bd = new AlmacenPrueba();
        var id = Poner(bd, Http(1, Ahora - 5), "d", 1)[0].Id;
        bd.Reabrir();
        Assert.Null(bd.Store.Migrado);
        Assert.Equal(1, bd.Store.Count());
        Assert.Equal(id, bd.Store.MaxId());
        Assert.Equal(EstadoPut.Duplicado, Poner(bd, Http(1, Ahora - 5), "d", 1)[0].Estado);
        Assert.Equal("2", bd.Consulta("SELECT v FROM meta WHERE k='schema_v'")[0][0]);
        Assert.Equal("1", bd.Consulta("SELECT v FROM meta WHERE k='data_v'")[0][0]);
    }

    [Fact]
    public void LecturaDeEventosDevuelveLosCamposYSoloLosNoNulos()
    {
        using var bd = new AlmacenPrueba();
        var ev = Http(5, Ahora - 5, status: 404L, dur: 12.0);
        ev["sess"] = "S1";
        ev["url"] = "/x/" + new string('a', 200);
        var id = Poner(bd, ev, "d", 5)[0].Id;
        var g = bd.Store.Get(id)!;
        Assert.Equal(true, g["detail_stripped"]);
        Assert.Equal(404L, g["status"]);
        Assert.Equal("S1", g["sess"]);
        Assert.Equal(1L, g["rev"]);
        Assert.Equal(12.0, g["dur"]);
        Assert.False(g.ContainsKey("ttfb"));                // null en la fila: no aparece
        Assert.Null(bd.Store.Get(id + 1000));
        var (filas, hueco, maxId) = bd.Store.RowsAfterId(0);
        Assert.False(hueco);
        Assert.Equal(id, maxId);
        Assert.Equal(SummaryKeys.Todas.Count, filas[0].Count);
        Assert.Equal(160, ((string)filas[0][SummaryKeys.Todas.ToList().IndexOf("url")]!).Length);   // URL del resumen recortada
        Assert.Single(bd.Store.ExportRecent(10));
    }

    [Fact]
    public void RowsAfterIdPaginaYAvisaDelHueco()
    {
        using var bd = new AlmacenPrueba();
        bd.Store.PutMany(Enumerable.Range(1, 12).Select(i => (Http(i, Ahora - 100 + i), (string?)"d", (long?)i)).ToList());
        var (filas, hueco, maxId) = bd.Store.RowsAfterId(2, limit: 5);
        Assert.True(hueco);
        Assert.Equal(5, filas.Count);
        Assert.Equal(7, maxId);
        var (resto, hueco2, max2) = bd.Store.RowsAfterId(7, limit: 50, recentS: 0);
        Assert.False(hueco2);
        Assert.Equal(6, resto.Count);               // 8..12 y el propio 7 (su ts >= ts del último visto - 0 s)
        Assert.Equal(12, max2);
    }

    [Fact]
    public void ElSueloDeRetencionUsaElRelojInyectado()
    {
        using var bd = new AlmacenPrueba(ahora: 1000, retencion: 100);
        Assert.Equal(900, bd.Store.RetentionFloor());
        Assert.Equal(1900, bd.Store.RetentionFloor(2000));
        bd.Store.SetRetention(50);
        Assert.Equal(950, bd.Store.RetentionFloor());
        using var otra = new AlmacenPrueba(retencion: 0);
        Assert.Equal(2592000, otra.Store.Retention);       // 0 equivale al defecto, como en Python
    }

    [Fact]
    public void LectorConPresupuestoInterrumpeUnaConsultaLarga()
    {
        using var bd = new AlmacenPrueba();
        using (var l = bd.Store.PrestarLector(presupuestoS: 0.05))
        {
            var ex = Assert.Throws<SqliteException>(() => EventStore.Filas(l.Conn,
                "WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM c WHERE x<2000000000) SELECT COUNT(*) FROM c"));
            Assert.Equal(9, ex.SqliteErrorCode);           // SQLITE_INTERRUPT
        }
        using var l2 = bd.Store.PrestarLector();            // el pool devuelve la conexión sin el plazo
        Assert.Equal(1000L, EventStore.Filas(l2.Conn,
            "WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM c WHERE x<1000) SELECT COUNT(*) FROM c")[0][0]);
    }

    [Fact]
    public async Task EscritoresYLectoresConcurrentesNoSePisan()
    {
        using var bd = new AlmacenPrueba();
        var parar = false;
        var lector = Task.Run(() =>
        {
            while (!Volatile.Read(ref parar))
            {
                bd.Store.Count();
                bd.Store.ExportRecent(50);
            }
        });
        Parallel.For(0, 4, h =>
        {
            for (var lote = 0; lote < 15; lote++)
            {
                bd.Store.PutMany(Enumerable.Range(0, 20).Select(i =>
                    (Http(h * 1000 + lote * 20 + i, Ahora - 100 + i), (string?)("d" + h), (long?)(lote * 20 + i))).ToList());
            }
        });
        Volatile.Write(ref parar, true);
        await lector;
        Assert.Equal(1200, bd.Store.Count());
        Assert.Equal(1200, bd.Escalar("SELECT SUM(n) FROM agg_n3600"));
    }

    [Fact]
    public void MigraUnEsquemaLegadoConCopiaPrevia()
    {
        using var bd = new AlmacenPrueba();
        bd.Store.Dispose();
        File.Delete(bd.Ruta);
        using (var c = EventStore.Abrir(bd.Ruta, SqliteOpenMode.ReadWriteCreate))
        {
            EventStore.Ejecutar(c, "CREATE TABLE events(id INTEGER PRIMARY KEY AUTOINCREMENT, data TEXT, detector TEXT, detector_local_id INTEGER)");
            EventStore.Ejecutar(c, "CREATE INDEX idx_legacy ON events(detector)");
            for (var i = 1; i <= 3; i++)
            {
                var ev = Http(i, Ahora - 10 * i, status: i == 2 ? 500L : 200L, dur: 10.0 * i);
                EventStore.Ejecutar(c, "INSERT INTO events(id,data,detector,detector_local_id) VALUES(?,?,?,?)",
                    (long)i * 10, System.Text.Json.JsonSerializer.Serialize(ev), "d", (long)i);
            }
            EventStore.Ejecutar(c, "INSERT INTO events(id,data) VALUES(99,'esto no es json')");
        }
        bd.Reabrir();
        var m = bd.Store.Migrado!;
        Assert.Equal(("legacy", 3), (m.Origen, m.Filas));
        Assert.StartsWith("t.sqlite.bak-pre-v2-", m.Copia);
        Assert.True(File.Exists(Path.Combine(bd.Carpeta, m.Copia)));
        Assert.Equal(new long[] { 10, 20, 30 }, bd.Consulta("SELECT id FROM events ORDER BY id").Select(f => (long)f[0]!));
        Assert.Equal(new long[] { 2, 1 }, bd.Consulta("SELECT cls, SUM(n) FROM agg_n60 GROUP BY cls ORDER BY cls").Select(f => (long)f[1]!));
        Assert.Equal(EstadoPut.Duplicado, Poner(bd, Http(2, Ahora - 20, status: 500L, dur: 20.0), "d", 2)[0].Estado);
        Assert.Equal(0, bd.Escalar("SELECT COUNT(*) FROM sqlite_master WHERE name='events_legacy'"));
        Assert.Equal("2", bd.Consulta("SELECT v FROM meta WHERE k='schema_v'")[0][0]);
    }

    // ---- agregados contra los eventos ----

    [Fact]
    public void LosConteosDeLosAgregadosCoincidenConLosEventos()
    {
        using var bd = new AlmacenPrueba();
        var rnd = new Random(5);
        var @base = Math.Floor(Ahora / 3600) * 3600 - 3 * 3600;
        string[] servicios = ["tcli", "servicelayer", "gate"];
        var items = new List<(Evento, string?, long?)>();
        for (var i = 0; i < 30000; i++)
        {
            var r = rnd.NextDouble();
            long status = r < .9 ? 200 : (r < .95 ? 404 : (r < .98 ? 500 : 304));
            var dur = Math.Exp(4.2 + 0.9 * Gauss(rnd));
            items.Add((Http(i + 1, @base + rnd.NextDouble() * 2.5 * 3600, servicios[rnd.Next(3)], status, dur), "d", i + 1));
        }
        for (var k = 0; k < items.Count; k += 500)
        {
            bd.Store.PutMany(items.Skip(k).Take(500));
        }
        // verdad: GROUP BY directo sobre events frente a agg_n60 (conteos exactos por cubo y clase)
        var real = bd.Consulta("SELECT CAST(ts/60 AS INTEGER), cls, COUNT(*) FROM events GROUP BY 1,2")
            .ToDictionary(f => ((long)f[0]!, (long)f[1]!), f => (long)f[2]!);
        var agg = bd.Consulta("SELECT b, cls, SUM(n) FROM agg_n60 GROUP BY b, cls")
            .ToDictionary(f => ((long)f[0]!, (long)f[1]!), f => (long)f[2]!);
        Assert.Equal(real, agg);
        Assert.Equal(30000, bd.Escalar("SELECT SUM(n) FROM agg_n3600"));
        var sumaReal = (double)bd.Consulta("SELECT SUM(dur) FROM events")[0][0]!;
        var sumaAgg = (double)bd.Consulta("SELECT SUM(sum_dur) FROM agg_n600")[0][0]!;
        Assert.True(Math.Abs(sumaReal - sumaAgg) < 1e-6 * sumaReal);
        // p95 del histograma frente al exacto, en cubos de 10 min con muestras suficientes
        var peor = 0.0;
        foreach (var b in bd.Consulta("SELECT DISTINCT b FROM agg_h600").Select(f => (long)f[0]!))
        {
            var durs = bd.Consulta("SELECT dur FROM events WHERE ts>=? AND ts<? AND kind='http' AND dur IS NOT NULL", b * 600.0, (b + 1) * 600.0)
                .Select(f => (double)f[0]!).ToList();
            if (durs.Count < 200)
            {
                continue;
            }
            var hist = bd.Consulta("SELECT bin, SUM(n) FROM agg_h600 WHERE b=? GROUP BY bin", b)
                .ToDictionary(f => (int)(long)f[0]!, f => (long)f[1]!);
            var ex = UtilAlmacen.P95Exacto(durs)!.Value;
            peor = Math.Max(peor, Math.Abs(UtilAlmacen.P95DesdeHistograma(hist)!.Value - ex) / ex);
        }
        Assert.InRange(peor, 0, 0.05);
    }

    [Fact]
    public void ElFiltroPorServicioYClaseCoincideEnAgregadosYEventos()
    {
        using var bd = new AlmacenPrueba();
        var @base = Math.Floor(Ahora / 60) * 60 - 7200;
        bd.Store.PutMany(Enumerable.Range(0, 2000).Select(i =>
            (Http(i + 1, @base + i * 2, i % 2 == 1 ? "servicelayer" : "tcli", i % 7 == 0 ? 500L : 200L), (string?)"d", (long?)(i + 1))).ToList());
        var exacto = bd.Escalar("SELECT COUNT(*) FROM events WHERE service='servicelayer' AND cls IN (4,5,0)");
        var agg = bd.Escalar("SELECT SUM(n) FROM agg_n60 WHERE service='servicelayer' AND cls IN (4,5,0)");
        Assert.Equal(exacto, agg);
        Assert.True(exacto > 0);
    }

    [Fact]
    public void LosEventosAntiguosNoEntranEnAgg60PeroSiEnLosDemasTiers()
    {
        using var bd = new AlmacenPrueba();
        var viejo = Ahora - 3 * 86400;
        bd.Store.PutMany(Enumerable.Range(1, 399).Select(i => (Http(i, viejo + i * 20), (string?)"d", (long?)i)).ToList());
        Assert.Equal(0, bd.Escalar("SELECT COUNT(*) FROM agg_n60"));
        Assert.Equal(399, bd.Escalar("SELECT SUM(n) FROM agg_n600"));
        Assert.Equal(399, bd.Escalar("SELECT SUM(n) FROM agg_h3600"));
    }

    [Fact]
    public void ElHistogramaInterpolaDentroDeLasCotas()
    {
        var rnd = new Random(1);
        var durs = Enumerable.Range(0, 20000).Select(_ => Math.Exp(3.5 + 1.1 * Gauss(rnd))).ToList();
        var hist = durs.GroupBy(UtilAlmacen.DurBin).ToDictionary(g => g.Key, g => (long)g.Count());
        var ex = UtilAlmacen.P95Exacto(durs)!.Value;
        Assert.True(Math.Abs(UtilAlmacen.P95DesdeHistograma(hist)!.Value - ex) / ex < 0.06);
    }

    private static double Gauss(Random r) =>
        Math.Sqrt(-2 * Math.Log(1 - r.NextDouble())) * Math.Cos(2 * Math.PI * r.NextDouble());

    // ---- secretos ----

    [Fact]
    public void NingunSecretoLlegaAlDisco()
    {
        using var bd = new AlmacenPrueba();
        var login = Http(1, Ahora, "servicelayer", 200L, 5.0);
        login["method"] = "POST";
        login["url"] = "/b1s/v1/Login?password=SuperSecretPw&x=1";
        login["req_headers"] = new List<object?> { new List<object?> { "Cookie", "B1SESSION=ck-123; ROUTEID=.node1" },
            new List<object?> { "Authorization", "Basic SuperSecretPw" } };
        login["req_body"] = new Dictionary<string, object?> { ["data"] = "{\"Password\":\"SuperSecretPw\"}" };
        login["res_body"] = new Dictionary<string, object?> { ["data"] = "{\"SessionId\":\"SESS-RAW-ID-001\"}" };
        login["res_headers"] = new List<object?> { new List<object?> { "Set-Cookie", "B1SESSION=SESS-RAW-ID-001; HttpOnly" } };
        var otro = Http(2, Ahora);
        otro["req_headers"] = new List<object?> { new List<object?> { "Authorization", "Bearer eyJhbGciOiJSUzI1NiJ9.eyJzaWQiOiJTSUQtWFlaLTkifQ.sigSECRETsig" } };
        bd.Store.PutMany(new[] { (login, (string?)"det", (long?)1), (otro, "det", 2) });
        var enVivo = LeerBytes(bd.Ruta) + LeerBytes(bd.Ruta + "-wal");
        bd.Store.Dispose();
        var blob = enVivo + LeerBytes(bd.Ruta) + LeerBytes(bd.Ruta + "-wal");
        foreach (var aguja in new[] { "SuperSecretPw", "ck-123", "SESS-RAW-ID-001", "sigSECRETsig", "eyJhbGciOiJSUzI1NiJ9", "Set-Cookie", "req_headers" })
        {
            Assert.DoesNotContain(aguja, blob);
        }
        using var st2 = new EventStore(bd.Ruta, maxDbMb: 0, reloj: () => Ahora);
        Assert.Contains("password=***", st2.Get(1)!.Url);
        Assert.DoesNotContain("SuperSecretPw", st2.Get(1)!.Url);
    }

    private static string LeerBytes(string ruta)
    {
        if (!File.Exists(ruta))
        {
            return "";
        }
        using var f = new FileStream(ruta, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var ms = new MemoryStream();
        f.CopyTo(ms);
        return System.Text.Encoding.Latin1.GetString(ms.ToArray());
    }
}
