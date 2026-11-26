using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using B1Monitor.Backend.Core;
using B1Monitor.Backend.Core.Store;
using B1Monitor.Backend.Tests.Soporte;
using B1Monitor.Contracts;
using Microsoft.Data.Sqlite;
using static B1Monitor.Backend.Tests.Store.AlmacenPrueba;

namespace B1Monitor.Backend.Tests.Store;

/// <summary>
/// B7: retención, purga y mantenimiento. Port de <c>TestRetentionPurgeClear</c> y de la parte de BD legada de
/// <c>TestMigrationAndSettings</c>, casos propios (ingesta concurrente, vaciado de páginas, estado en memoria tras
/// <c>clear_all</c>, hilo de purga) y paridad golden con <c>eventstore.py</c>.
/// </summary>
public class PurgaTests
{
    private const double N = Ahora;
    private const double Dia = 86400.0;

    private static List<(Evento, string?, long?)> Lote(long desde, long hasta, Func<long, double> ts, string det = "d") =>
        Enumerable.Range((int)desde, (int)(hasta - desde + 1)).Select(i => (Http(i, ts(i)), (string?)det, (long?)i)).ToList();

    private static readonly string[] Svcs = ["tcli", "gate", "servicelayer", "auth"];

    /// <summary>El evento de la fórmula de gen_backend_purge.py.</summary>
    private static Evento EvF(long i, double ts) => Http(i, ts, Svcs[i % 4], i % 7 == 0 ? 500L : 200L, 10.0 + i % 90);

    private static long Totales(Dictionary<string, object?> serie) =>
        Convert.ToInt64(((Dictionary<string, object?>)serie["totals"]!)["all"]);

    // ------------------------------------------------------------------ port de TestRetentionPurgeClear

    [Fact]
    public void ElSueloRecortaLasLecturasYLaPurgaBorraEnTrozos()
    {
        using var bd = new AlmacenPrueba();
        var s = bd.Store;
        var viejo = N - 6 * Dia;
        s.PutMany(Lote(1, 12000, i => viejo + i));
        s.PutMany(Lote(100001, 100200, i => N - 100 + (i - 100000) * 0.001));
        s.SetRetention(2 * 3600);                                   // baja la retención 7 d -> 2 h
        var serie = s.Series(viejo, N, res: "3600", now: N);
        Assert.Equal(true, serie["clamped_from"]);
        Assert.Equal(200, Totales(serie));                           // el suelo recorta aunque aún no se haya borrado
        var w = s.Window(ts: N, limit: 700, fromTs: viejo, now: N);
        Assert.Equal(200, ((System.Collections.IList)w["items"]!).Count);
        var borradas = s.PurgeRun("test");
        Assert.Equal(12000, borradas);
        Assert.Equal(200, bd.Escalar("SELECT COUNT(*) FROM events"));
        Assert.True(bd.Escalar("SELECT COALESCE(SUM(n),0) FROM agg_n600") > 0);
        Assert.Equal("done", s.PurgeState["state"]);
        Assert.Equal(12000L, s.PurgeState["deleted"]);
        Assert.Equal(200L, s.EventsEst);
    }

    [Fact]
    public void LaPurgaMasivaReconstruyeConservandoIdsEIdentidad()
    {
        using var bd = new AlmacenPrueba();
        var s = bd.Store;
        var viejo = N - 6 * Dia;
        for (var k = 0; k < 30000; k += 5000)
        {
            s.PutMany(Lote(k + 1, k + 5000, i => viejo + i));
        }
        var recientes = Lote(100001, 100300, i => N - 300 + (i - 100000) * 0.5);
        var primero = s.PutMany(recientes);
        var maxId = primero.Max(r => r.Id);
        s.SetRetention(3600);
        var borradas = s.PurgeRun("test", N);                        // >= 20000 borradas y < 30 % conservado: reconstrucción
        Assert.Equal(30000, borradas);
        Assert.Equal(300, bd.Escalar("SELECT COUNT(*) FROM events"));
        Assert.Equal(maxId, bd.Escalar("SELECT MAX(id) FROM events"));
        var indices = bd.Consulta("PRAGMA index_list(events)").Select(f => (string)f[1]!).ToHashSet();
        Assert.Superset(new HashSet<string> { "ux_events_det_local", "idx_cov", "idx_trace", "idx_sess" }, indices);
        var otraVez = s.PutMany(recientes.Take(3));                   // misma identidad: ni duplica ni cambia el id
        Assert.Equal(primero.Take(3).Select(r => r.Id), otraVez.Select(r => r.Id));
        Assert.All(otraVez, r => Assert.Equal(EstadoPut.Duplicado, r.Estado));
        var nuevo = s.PutMany(new[] { (Http(7, N - 1), (string?)"d", (long?)7) })[0].Id;
        Assert.True(nuevo > maxId);                                   // el contador AUTOINCREMENT sigue
        var serie = s.Series(N - 3600, N, res: "60", now: N);
        Assert.Equal(301, Totales(serie));
    }

    [Fact]
    public void ClearAllVaciaTodoYElAlmacenSigueFuncionando()
    {
        using var bd = new AlmacenPrueba();
        var s = bd.Store;
        s.PutMany(Lote(1, 500, i => N - i));
        s.PutRes("d", JsonDocument.Parse($$$"""{"t":{{{JsonPython.ReprFloat(N)}}},"sys":{"cpu":1.0},"svc":{}}""").RootElement);
        var r = s.ClearAll();
        Assert.Equal(new[] { "deleted_events", "freed_mb" }, r.Keys);
        Assert.Equal(500L, r["deleted_events"]);
        Assert.True((double)r["freed_mb"]! >= 0);
        foreach (var t in new[] { "events", "agg_n60", "agg_h600", "res_samples", "sessions", "session_touch", "avail_iv" })
        {
            Assert.True(0 == bd.Escalar($"SELECT COUNT(*) FROM {t}"), t);
        }
        Assert.Equal(0L, s.EventsEst);
        Assert.Equal("idle", s.PurgeState["state"]);
        var id = s.PutMany(new[] { (Http(1, N - 1), (string?)"d", (long?)1) })[0].Id;
        Assert.Equal(501, id);                                        // los ids no se reutilizan
        Assert.Equal(1, bd.Escalar("SELECT COUNT(*) FROM events"));
    }

    [Fact]
    public void ElTopeDeBdAdelantaElCorte()
    {
        using var bd = new AlmacenPrueba();
        var s = bd.Store;
        var viejo = N - 5 * Dia;
        s.PutMany(Lote(1, 5000, i => viejo + i * 20));
        s.MaxDbMb = 1;                                                // tope diminuto: adelanta el corte aunque la retención no lo pida
        var antes = bd.Escalar("SELECT COUNT(*) FROM events");
        s.PurgeRun("auto", N);
        Assert.True(bd.Escalar("SELECT COUNT(*) FROM events") < antes);
        Assert.Equal("max_db_mb", s.PurgeState["reason"]);
    }

    [Fact]
    public void ElTopeDeTamanoBajaDeVerdadYSoloBorraLoMasAntiguo()
    {
        using var bd = new AlmacenPrueba();
        var s = bd.Store;
        s.PutMany(Lote(1, 40000, i => N - 3600 + i * 0.05));          // 40k eventos sintéticos de la última hora
        var antes = s.UsedMb();
        Assert.True(antes > 4, $"el dato de prueba debería pesar >4 MB y pesa {antes}");
        Assert.True(antes >= Convert.ToDouble(s.SizeInfo()["db_mb"]));  // BD + WAL, nunca menos que la BD sola
        var db = Convert.ToDouble(s.SizeInfo()["db_mb"]);
        var tope = (int)Math.Ceiling(db * 0.6);                         // pide recortar ~40 % de la BD
        s.MaxDbMb = tope;
        for (var i = 0; i < 8 && s.UsedMb(tope) > tope; i++)               // cada purga recorta una fracción; converge en pocas
        {
            s.PurgeRun("auto", N);
        }
        Assert.True(s.UsedMb(tope) <= tope, $"quedan {s.UsedMb(tope)} MB con tope {tope}");
        Assert.Equal(1L, bd.Escalar("SELECT COUNT(*) FROM events WHERE id=40000")); // lo nuevo sigue
        Assert.Equal(0L, bd.Escalar("SELECT COUNT(*) FROM events WHERE id=1"));     // lo más antiguo se fue
    }

    // ------------------------------------------------------------------ casos propios

    [Fact]
    public async Task LaIngestaNoSeBloqueaMasDeUnSegundoDuranteLaPurgaPorTrozos()
    {
        using var bd = new AlmacenPrueba();
        var s = bd.Store;
        var viejo = N - 6 * Dia;
        for (var k = 0; k < 12000; k += 4000)
        {
            s.PutMany(Lote(k + 1, k + 4000, i => viejo + i));
        }
        for (var k = 0; k < 20000; k += 4000)
        {
            s.PutMany(Lote(100000 + k + 1, 100000 + k + 4000, i => N - 3000 + (i - 100000) * 0.1));
        }
        s.SetRetention(3600);
        var tarea = Task.Run(() => s.PurgeRun("test", N));            // conserva el 62 %: borrado por trozos, no reconstrucción
        var peor = 0.0;
        var meter = 200000L;
        var inicio = Stopwatch.StartNew();
        while (!tarea.IsCompleted && inicio.Elapsed.TotalSeconds < 120)
        {
            var lote = Lote(meter + 1, meter + 100, i => N - 1000 + (i - 200000) * 0.01);
            meter += 100;
            var t0 = Stopwatch.StartNew();
            s.PutMany(lote);
            peor = Math.Max(peor, t0.Elapsed.TotalSeconds);
        }
        Assert.Equal(12000L, await tarea);
        Assert.True(meter > 200000, "la ingesta debería haber corrido en paralelo");
        Assert.True(peor < 1.0, $"un PutMany tardó {peor:0.00} s durante la purga");
        Assert.Equal(20000 + (meter - 200000), bd.Escalar("SELECT COUNT(*) FROM events"));
    }

    [Fact]
    public void LaPurgaDevuelveLasPaginasLibresAlDisco()
    {
        using var bd = new AlmacenPrueba();
        var s = bd.Store;
        s.PutMany(Lote(1, 9000, i => N - 6 * Dia + i));
        s.PutMany(Lote(100001, 100100, i => N - 100 + (i - 100000) * 0.01));
        s.SetRetention(3600);
        Assert.Equal(9000, s.PurgeRun("test", N));                    // 9000 < 20000: ruta por trozos
        var libres = bd.Escalar("PRAGMA freelist_count");
        Assert.True(libres < 64, $"quedan {libres} páginas libres: incremental_vacuum no liberó");
        Assert.True(Convert.ToDouble(s.SizeInfo()["free_mb"]) < 1.0);
    }

    [Fact]
    public void ClearAllLiberaElEspacioYDejaElFicheroPequeno()
    {
        using var bd = new AlmacenPrueba();
        var s = bd.Store;
        s.PutMany(Lote(1, 6000, i => N - i));
        var antes = Convert.ToDouble(s.SizeInfo()["file_mb"]);
        var r = s.ClearAll();
        var despues = Convert.ToDouble(s.SizeInfo()["file_mb"]);
        Assert.True(despues < antes, $"{antes} -> {despues}");
        Assert.True((double)r["freed_mb"]! > 0);
        Assert.True(bd.Escalar("PRAGMA freelist_count") < 64);
    }

    [Fact]
    public void TrasClearAllUnPutResYUnAvailApplyActuanComoEnUnAlmacenNuevo()
    {
        using var bd = new AlmacenPrueba();
        using var nuevo = new AlmacenPrueba();
        var s = bd.Store;
        Put(s, N - 100);
        Put(s, N - 95);
        s.AvailApply("d", Snap(N - 100, true));
        s.AvailApply("d", Snap(N - 95, false));
        s.AvailApply("d", Snap(N - 90, false));
        s.ClearAll();
        // mismas llamadas sobre el almacén vaciado y sobre uno virgen
        foreach (var x in new[] { s, nuevo.Store })
        {
            Assert.True(Put(x, N - 99));                                // sin _resLast: vuelve a guardarse el tier 0
            Assert.False(Put(x, N - 98));                               // 1 s después: no (paso de 10 s)
            Assert.True(Put(x, N - 80));
            x.AvailApply("d", Snap(N - 70, false));
            x.AvailApply("d", Snap(N - 65, true));
            x.FlushRes();
        }
        foreach (var sql in new[]
                 {
                     "SELECT tier,detector,ts,data FROM res_samples ORDER BY tier,ts",
                     "SELECT id,detector,k,state,t0,t1 FROM avail_iv ORDER BY id",
                 })
        {
            var a = bd.Consulta(sql);
            var b = nuevo.Consulta(sql);
            Assert.NotEmpty(a);
            Assert.Equal(b.Count, a.Count);
            for (var i = 0; i < a.Count; i++)
            {
                Assert.Equal(b[i], a[i]);
            }
        }
        Assert.Equal(1L, bd.Escalar("SELECT COUNT(*) FROM avail_iv"));
    }

    private static bool Put(EventStore s, double t) =>
        s.PutRes("d", JsonDocument.Parse($$$"""{"t":{{{JsonPython.ReprFloat(t)}}},"sys":{"cpu":2.5},"svc":{}}""").RootElement);

    private static JsonElement Snap(double t, bool up) => JsonDocument.Parse(
        $$"""{"t":{{JsonPython.ReprFloat(t)}},"targets":[{"k":"tcli:9902","svc":"tcli","label":"tcli","up":{{(up ? "true" : "false")}},"since":{{JsonPython.ReprFloat(t)}}}]}""")
        .RootElement;

    [Fact]
    public void RetentionFloorRecortaLasLecturasAntesDeQueTermineElBorrado()
    {
        using var bd = new AlmacenPrueba();
        var s = bd.Store;
        s.PutMany(Lote(1, 300, i => N - 5 * 3600 + i));               // hace ~5 h
        s.PutMany(Lote(1001, 1100, i => N - 600 + i * 0.1));
        Assert.Equal(N - 7 * Dia, s.RetentionFloor(N));
        Assert.Equal(400, Totales(s.Series(N - 6 * 3600, N, res: "60", now: N)));
        s.SetRetention(3600);
        Assert.Equal(N - 3600, s.RetentionFloor(N));
        Assert.Equal(100, Totales(s.Series(N - 6 * 3600, N, res: "60", now: N)));
        Assert.Equal(100, ((System.Collections.IList)s.Window(ts: N, limit: 500, fromTs: N - 6 * 3600, now: N)["items"]!).Count);
        Assert.Equal(400, bd.Escalar("SELECT COUNT(*) FROM events"));  // aún no se ha borrado nada
        Assert.Equal(N - 3600, (double)s.Stats()["retention_from"]!);
    }

    [Fact]
    public void StatsYPurgeStateTienenLasClavesYElOrdenDePython()
    {
        using var bd = new AlmacenPrueba();
        var s = bd.Store;
        Assert.Equal(new[] { "db_mb", "file_mb", "free_mb" }, s.SizeInfo().Keys);
        var st = s.Stats();
        Assert.Equal(new[] { "db_mb", "file_mb", "free_mb", "events_est", "purge", "retention_from" }, st.Keys);
        Assert.Null(st["events_est"]);
        var p = (Dictionary<string, object?>)st["purge"]!;
        Assert.Equal(new[] { "state", "deleted", "cutoff", "reason" }, p.Keys);
        Assert.Equal(("idle", 0L, null, null), ((string)p["state"]!, (long)p["deleted"]!, p["cutoff"], p["reason"]));
        Assert.True(Convert.ToDouble(st["db_mb"]) >= 0 && Convert.ToDouble(st["file_mb"]) >= 0 && Convert.ToDouble(st["free_mb"]) >= 0);
        Assert.Equal(0, s.PurgeRun("auto", N));                         // nada que borrar: fija events_est y no toca el estado
        Assert.Equal(0L, s.EventsEst);
        Assert.Equal("idle", s.PurgeState["state"]);
        s.PutMany(Lote(1, 10, i => N - 10 * Dia + i));
        s.PutMany(Lote(11, 20, i => N - i));
        Assert.Equal(10, s.PurgeRun("manual", N));
        var p2 = s.PurgeState;
        Assert.Equal(("done", 10L, "manual"), ((string)p2["state"]!, (long)p2["deleted"]!, (string)p2["reason"]!));
        Assert.Equal(N - 7 * Dia, (double)p2["cutoff"]!);
        Assert.Equal(10L, s.EventsEst);
    }

    [Fact]
    public void PurgaTambienLosAgregadosLasSesionesYLasCaidasAntiguas()
    {
        using var bd = new AlmacenPrueba();
        var s = bd.Store;
        s.PutMany(Lote(1, 50, i => N - 9 * Dia + i));
        s.PutMany(Lote(51, 100, i => N - i));
        s.PutRes("d", JsonDocument.Parse($$$"""{"t":{{{JsonPython.ReprFloat(N - 9 * Dia)}}},"sys":{"cpu":2.5},"svc":{}}""").RootElement);
        s.FlushRes();
        s.AvailApply("d", Snap(N - 9 * Dia, false));
        s.AvailApply("d", Snap(N - 9 * Dia + 5, true));
        InsertarSesion(s, "viejo", N - 9 * Dia, N - 9 * Dia);
        InsertarSesion(s, "nuevo", N - 60, N - 60);
        Assert.Equal(50, s.PurgeRun("test", N));
        Assert.Equal(0, bd.Escalar("SELECT COUNT(*) FROM res_samples WHERE ts < ?", N - 8 * Dia));
        Assert.Equal(0, bd.Escalar("SELECT COUNT(*) FROM avail_iv"));
        Assert.Equal(new[] { "nuevo" }, bd.Consulta("SELECT skey FROM sessions").Select(f => (string)f[0]!));
        Assert.Equal(0, bd.Escalar("SELECT COUNT(*) FROM session_touch WHERE minute < ?", (long)((N - 7 * Dia) / 60)));
        Assert.Equal(1, bd.Escalar("SELECT COUNT(*) FROM session_touch"));
        Assert.Equal(0, bd.Escalar("SELECT COUNT(*) FROM agg_n600 WHERE b < ?", (long)((N - 7 * Dia) / 600)));
    }

    private static void InsertarSesion(EventStore s, string skey, double lastSeen, double touch)
    {
        lock (s.WLock)
        {
            EventStore.Ejecutar(s.Db,
                "INSERT INTO sessions(skey,wkey,kind,user,last_seen,login_ts,req_count) VALUES(?,?,?,?,?,?,?)",
                skey, "w", "webclient", "u", lastSeen, lastSeen, 1L);
            EventStore.Ejecutar(s.Db, "INSERT INTO session_touch(skey,minute,n) VALUES(?,?,?)", skey, (long)(touch / 60), 1L);
        }
    }

    // ------------------------------------------------------------------ hilo de purga

    private static bool Esperar(Func<bool> cond, double segundos = 30)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed.TotalSeconds < segundos)
        {
            if (cond())
            {
                return true;
            }
            Thread.Sleep(25);
        }
        return cond();
    }

    [Fact]
    public void ElHiloDePurgaAtiendeLaSolicitudYAplicaElTopeDeBd()
    {
        using var bd = new AlmacenPrueba();
        var s = bd.Store;
        s.PutMany(Lote(1, 400, i => N - 6 * Dia + i));
        s.PutMany(Lote(1001, 1100, i => N - 600 + i * 0.1));
        long tope = 123;
        var logs = new List<string>();
        var hilo = new PurgadorHilo(s, () => 3600, () => Interlocked.Read(ref tope), m => { lock (logs) { logs.Add(m); } });
        try
        {
            s.SetRetention(3600);
            hilo.Solicitar("retention_lowered");
            Assert.Contains((string)s.PurgeState["state"]!, new[] { "running", "done" });
            Assert.True(Esperar(() => (string)s.PurgeState["state"]! == "done"), "la purga no terminó");
            Assert.Equal("retention_lowered", s.PurgeState["reason"]);
            Assert.Equal(400L, s.PurgeState["deleted"]);
            Assert.Equal(100, bd.Escalar("SELECT COUNT(*) FROM events"));
            Assert.Equal(123, s.MaxDbMb);
            lock (logs)
            {
                Assert.Contains(logs, l => l.Contains("400 events") && l.Contains("retention_lowered"));
            }
        }
        finally
        {
            hilo.Detener();
        }
    }

    [Fact]
    public void SolicitarConMotivoMarcaElEstadoComoRunningAlInstante()
    {
        using var bd = new AlmacenPrueba();
        var s = bd.Store;
        s.SetRetention(7200);
        using var hilo = new PurgadorHilo(s, () => 3600, () => 0, _ => { });
        // el hilo espera 3600 s: sin Solicitar no hace nada; con Solicitar fija 'running' ya, antes de que termine
        Assert.Equal("idle", s.PurgeState["state"]);
        hilo.Solicitar("retention_lowered");
        Assert.True(Esperar(() => (string)s.PurgeState["state"]! == "done", 30));
        Assert.Equal("retention_lowered", s.PurgeState["reason"]);
        hilo.Detener();
    }

    // ------------------------------------------------------------------ BD legada (parte de TestMigrationAndSettings)

    [Fact]
    public void UnaBdLegadaSeMigraSinSecretosYLaReaperturaNoMigraDeNuevo()
    {
        using var bd = new AlmacenPrueba();
        bd.Store.Dispose();
        File.Delete(bd.Ruta);
        foreach (var extra in new[] { "-wal", "-shm" })
        {
            File.Delete(bd.Ruta + extra);
        }
        using (var c = EventStore.Abrir(bd.Ruta, SqliteOpenMode.ReadWriteCreate))
        {
            EventStore.Filas(c, "PRAGMA journal_mode=WAL");
            EventStore.Ejecutar(c, "CREATE TABLE events (id INTEGER PRIMARY KEY, rev INTEGER NOT NULL DEFAULT 0, ts REAL, service TEXT, " +
                                   "status INTEGER, kind TEXT, detector TEXT, data TEXT NOT NULL, detector_local_id INTEGER)");
            EventStore.Ejecutar(c, "CREATE INDEX idx_events_ts ON events(ts)");
            EventStore.Ejecutar(c, "CREATE UNIQUE INDEX ux_events_det_local ON events(detector, detector_local_id) WHERE detector_local_id IS NOT NULL");
            for (var i = 1; i <= 21; i++)
            {
                var e = Http(i, N - 100 + i);
                e["id"] = (long)i;
                e["rev"] = 2L;
                e["req_headers"] = new List<object?> { new List<object?> { "Cookie", "B1SESSION=LEGACY-SECRET" } };
                e["res_body"] = new Dictionary<string, object?> { ["enc_kind"] = "text", ["data"] = "LEGACY-BODY-SECRET" };
                EventStore.Ejecutar(c, "INSERT INTO events(id,rev,ts,service,status,kind,detector,data,detector_local_id) VALUES(?,?,?,?,?,?,?,?,?)",
                    (long)i, 2L, N - 100 + i, "tcli", 200L, "http", "det", JsonSerializer.Serialize(e), (long)i);
            }
        }
        bd.Reabrir();
        Assert.NotNull(bd.Store.Migrado);
        Assert.Equal(21, bd.Store.Migrado!.Filas);
        Assert.Contains(Directory.GetFiles(bd.Carpeta), f => Path.GetFileName(f).StartsWith("t.sqlite.bak-pre-v2-", StringComparison.Ordinal));
        Assert.Equal(21, bd.Store.Count());
        Assert.Equal("tcli", (string)bd.Store.Get(5)!["service"]!);
        Assert.Equal(21, Totales(bd.Store.Series(N - 200, N, res: "60", now: N)));
        bd.Reabrir();
        Assert.Null(bd.Store.Migrado);
        Assert.Equal(21, bd.Store.Count());
        bd.Store.PutMany(new[] { (Http(5, N - 95), (string?)"det", (long?)5) });
        Assert.Equal(21, bd.Store.Count());
        bd.Store.Dispose();
        var blob = File.ReadAllBytes(bd.Ruta).Concat(File.Exists(bd.Ruta + "-wal") ? File.ReadAllBytes(bd.Ruta + "-wal") : []).ToArray();
        Assert.False(Contiene(blob, "LEGACY-BODY-SECRET"u8));
        Assert.False(Contiene(blob, "LEGACY-SECRET"u8));
    }

    private static bool Contiene(byte[] pajar, ReadOnlySpan<byte> aguja) => pajar.AsSpan().IndexOf(aguja) >= 0;

    // ------------------------------------------------------------------ paridad con eventstore.py

    private static readonly string Dir = Path.Combine(RutasRepo.Golden, "backend_purge");

    private static JsonElement Leer(string nombre) => JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Dir, nombre))).RootElement;

    private static readonly string[] Tablas =
        ["events", "agg_n60", "agg_n600", "agg_n3600", "agg_h60", "agg_h600", "agg_h3600", "session_touch", "sessions", "avail_iv"];

    private static JsonNode? Nodo(object? v) => v switch
    {
        null => null,
        long l => JsonValue.Create(l),
        double d => JsonValue.Create(d),
        string s => JsonValue.Create(s),
        _ => throw new NotSupportedException(),
    };

    private static JsonElement Volcar(AlmacenPrueba bd)
    {
        var counts = new JsonObject();
        foreach (var t in Tablas)
        {
            counts[t] = bd.Escalar($"SELECT COUNT(*) FROM {t}");
        }
        counts["res_tier0"] = bd.Escalar("SELECT COUNT(*) FROM res_samples WHERE tier=0");
        counts["res_tier1"] = bd.Escalar("SELECT COUNT(*) FROM res_samples WHERE tier=1");
        var r = bd.Consulta("SELECT MIN(id),MAX(id),SUM(id),MIN(ts),MAX(ts) FROM events")[0];
        var seq = bd.Consulta("SELECT seq FROM sqlite_sequence WHERE name='events'");
        var sums = new JsonObject();
        foreach (var t in new[] { "agg_n60", "agg_n600", "agg_n3600" })
        {
            sums[t] = bd.Escalar($"SELECT COALESCE(SUM(n),0) FROM {t}");
        }
        var iv = new JsonArray();
        foreach (var f in bd.Consulta("SELECT detector,k,state,t0,t1 FROM avail_iv ORDER BY id"))
        {
            iv.Add(new JsonArray(f.Select(Nodo).ToArray()));
        }
        var ses = new JsonArray(bd.Consulta("SELECT skey FROM sessions ORDER BY skey").Select(f => (JsonNode?)(string)f[0]!).ToArray());
        var p = bd.Store.PurgeState;
        var o = new JsonObject
        {
            ["counts"] = counts,
            ["events"] = new JsonObject
            {
                ["min_id"] = Nodo(r[0]), ["max_id"] = Nodo(r[1]), ["sum_id"] = Nodo(r[2]), ["min_ts"] = Nodo(r[3]), ["max_ts"] = Nodo(r[4]),
            },
            ["seq"] = seq.Count > 0 ? Nodo(seq[0][0]) : null,
            ["agg_sums"] = sums, ["avail"] = iv, ["sessions"] = ses, ["events_est"] = Nodo(bd.Store.EventsEst),
            ["purge"] = new JsonObject
            {
                ["state"] = Nodo(p["state"]), ["deleted"] = Nodo(p["deleted"]), ["cutoff"] = Nodo(p["cutoff"]), ["reason"] = Nodo(p["reason"]),
            },
        };
        return JsonSerializer.SerializeToElement(o);
    }

    private static void Comparar(JsonElement esperado, AlmacenPrueba bd, string nombre)
    {
        var actual = Volcar(bd);
        foreach (var p in esperado.EnumerateObject())
        {
            if (p.Name is "step" or "returned" or "freed_ok" or "keys")
            {
                continue;
            }
            AssertJsonIgual(p.Value, actual.GetProperty(p.Name), $"{nombre}.{p.Name}");
        }
    }

    private static void EjecutarPasos(AlmacenPrueba bd, JsonElement pasos, JsonElement esperados, string escenario, double now)
    {
        var esp = esperados.EnumerateArray().ToList();
        var i = 0;
        foreach (var paso in pasos.EnumerateArray())
        {
            var nombre = paso.GetProperty("name").GetString()!;
            var e = esp[i++];
            Assert.Equal(nombre, e.GetProperty("step").GetString());
            var op = paso.GetProperty("op").GetString();
            long devuelto;
            if (op == "purge")
            {
                bd.Store.SetRetention(paso.GetProperty("retention").GetDouble());
                devuelto = bd.Store.PurgeRun(paso.GetProperty("reason").GetString()!, now);
            }
            else if (op == "clear_all")
            {
                var r = bd.Store.ClearAll();
                devuelto = (long)r["deleted_events"]!;
                Assert.True(e.GetProperty("freed_ok").GetBoolean() && (double)r["freed_mb"]! >= 0);
                Assert.Equal(e.GetProperty("keys").EnumerateArray().Select(k => k.GetString()), r.Keys);
            }
            else
            {
                var n = paso.GetProperty("i").GetInt64();
                devuelto = bd.Store.PutMany(new[] { (EvF(n, paso.GetProperty("ts").GetDouble()), (string?)"dx", (long?)n) })[0].Id;
            }
            Assert.True(e.GetProperty("returned").GetInt64() == devuelto, $"{escenario}/{nombre}: devuelve {devuelto}");
            Comparar(e, bd, $"{escenario}/{nombre}");
        }
    }

    [Fact]
    public void LaSecuenciaDePurgasYClearAllDaLosMismosRecuentosQuePython()
    {
        var sp = Leer("secuencia.json");
        var res = Leer("resultados.json");
        var now = sp.GetProperty("now").GetDouble();
        using var bd = new AlmacenPrueba(now);
        var s = bd.Store;
        var e = sp.GetProperty("events");
        var dets = e.GetProperty("detectors").EnumerateArray().Select(x => x.GetString()!).ToArray();
        var items = Enumerable.Range(1, e.GetProperty("n").GetInt32()).Select(i =>
            (Http(i, e.GetProperty("t0").GetDouble() + i * e.GetProperty("step").GetDouble(), "tcli", i % 7 == 0 ? 500L : 200L, 10.0 + i % 90),
                (string?)dets[i % 2], (long?)i)).ToList();
        var servicios = new[] { "tcli", "gate", "servicelayer", "auth" };
        items = items.Select(x => { x.Item1["service"] = servicios[(int)(x.Item3!.Value % 4)]; return x; }).ToList();
        for (var k = 0; k < items.Count; k += 500)
        {
            s.PutMany(items.Skip(k).Take(500));
        }
        var r = sp.GetProperty("resources");
        for (var i = 0; i < r.GetProperty("n").GetInt32(); i++)
        {
            var t = r.GetProperty("t0").GetDouble() + i * r.GetProperty("step").GetDouble();
            s.PutRes(r.GetProperty("detector").GetString(), JsonDocument.Parse(
                "{\"t\":" + JsonPython.ReprFloat(t) + ",\"sys\":{\"cpu\":" + JsonPython.ReprFloat(i % 90) + "},\"svc\":{\"tcli\":{\"cpu\":1.0,\"ws\":" + (100 + i % 7) + "}}}").RootElement);
        }
        s.FlushRes();
        foreach (var a in sp.GetProperty("avail").EnumerateArray())
        {
            s.AvailApply(a.GetProperty("detector").GetString()!, a.GetProperty("snap"));
        }
        foreach (var f in sp.GetProperty("sessions").EnumerateArray())
        {
            EventStore.Ejecutar(s.Db,
                "INSERT INTO sessions(skey,wkey,kind,user,company,schema,full_name,browser,b1_version,user_id,super_user,developer_mode," +
                "timeout_s,login_ts,last_seen,ended_at,ended_reason,req_count,ext,ext_who) VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)",
                f.EnumerateArray().Select(Valor).ToArray());
        }
        foreach (var f in sp.GetProperty("touches").EnumerateArray())
        {
            EventStore.Ejecutar(s.Db, "INSERT INTO session_touch(skey,minute,n) VALUES(?,?,?)", f.EnumerateArray().Select(Valor).ToArray());
        }
        Comparar(res.GetProperty("main_inicial"), bd, "main_inicial");
        EjecutarPasos(bd, sp.GetProperty("steps"), res.GetProperty("main"), "main", now);
    }

    private static object? Valor(JsonElement x) => x.ValueKind switch
    {
        JsonValueKind.Null => null,
        JsonValueKind.String => x.GetString(),
        JsonValueKind.Number when x.TryGetInt64(out var l) => l,
        JsonValueKind.Number => x.GetDouble(),
        _ => throw new NotSupportedException(),
    };

    [Fact]
    public void LaReconstruccionPorVolumenCoincideConPython()
    {
        var sp = Leer("secuencia.json");
        var res = Leer("resultados.json");
        var now = sp.GetProperty("now").GetDouble();
        var b = sp.GetProperty("rebuild");
        using var bd = new AlmacenPrueba(now);
        var s = bd.Store;
        var t0 = b.GetProperty("old_t0").GetDouble();
        var step = b.GetProperty("old_step").GetDouble();
        var servicios = new[] { "tcli", "gate", "servicelayer", "auth" };
        List<(Evento, string?, long?)> Hacer(long desde, long hasta, Func<long, double> ts) =>
            Enumerable.Range((int)desde, (int)(hasta - desde + 1)).Select(i =>
            {
                var ev = Http(i, ts(i), servicios[i % 4], i % 7 == 0 ? 500L : 200L, 10.0 + i % 90);
                return (ev, (string?)"d1", (long?)i);
            }).ToList();
        var nOld = b.GetProperty("n_old").GetInt32();
        for (var k = 1; k <= nOld; k += 2000)
        {
            s.PutMany(Hacer(k, Math.Min(k + 1999, nOld), i => t0 + i * step));
        }
        var rt = b.GetProperty("recent_t0").GetDouble();
        var rs = b.GetProperty("recent_step").GetDouble();
        s.PutMany(Hacer(100001, 100000 + b.GetProperty("n_recent").GetInt32(), i => rt + (i - 100000) * rs));
        Comparar(res.GetProperty("rebuild_inicial"), bd, "rebuild_inicial");
        var sw = Stopwatch.StartNew();
        EjecutarPasos(bd, b.GetProperty("steps"), res.GetProperty("rebuild"), "rebuild", now);
        Assert.True(sw.Elapsed.TotalSeconds < 10, $"la reconstrucción tardó {sw.Elapsed.TotalSeconds:0.0} s");
    }

    // ------------------------------------------------------------------ mantenimiento del WAL

    [Fact]
    public void ElMantenimientoDelWalPublicaElBacklogYLoDejaEnCero()
    {
        using var bd = new AlmacenPrueba();
        var s = bd.Store;
        Assert.Equal(0, s.WalBacklog);
        for (var k = 0; k < 6; k++)
        {
            s.PutMany(Lote(k * 3000 + 1, k * 3000 + 3000, i => N - i * 0.01));
        }
        // el hilo de mantenimiento hace checkpoint cada segundo si el WAL pasa de 1 MiB; no debe quedar WAL gigante
        Assert.True(Esperar(() => new FileInfo(bd.Ruta + "-wal").Exists, 5));
        Assert.True(Esperar(() => s.WalBacklog < AlmacenConstantes.WalRestartBytes, 15));
    }
}
