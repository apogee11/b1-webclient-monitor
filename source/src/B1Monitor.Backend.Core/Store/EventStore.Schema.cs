using System.Globalization;
using System.Text.Json;
using B1Monitor.Contracts;
using Microsoft.Data.Sqlite;

namespace B1Monitor.Backend.Core.Store;

public sealed partial class EventStore
{
    // El SQL de tablas e índices es el de eventstore.py, carácter por carácter: ambos backends comparten fichero.
    internal static void CrearTablaEvents(SqliteConnection db) => Ejecutar(db,
        """
        CREATE TABLE IF NOT EXISTS events(
                        id INTEGER PRIMARY KEY AUTOINCREMENT,
                        rev INTEGER NOT NULL DEFAULT 1,
                        ts REAL, te REAL, service TEXT, kind TEXT,
                        cls INTEGER NOT NULL DEFAULT 0, ext INTEGER NOT NULL DEFAULT 0, dur REAL,
                        url TEXT, sess TEXT, trace TEXT,
                        detector TEXT, detector_local_id INTEGER,
                        data TEXT NOT NULL)
        """);

    internal static void CrearIndicesEvents(SqliteConnection db)
    {
        Ejecutar(db, "CREATE UNIQUE INDEX IF NOT EXISTS ux_events_det_local ON events(detector, detector_local_id)");
        Ejecutar(db, "CREATE INDEX IF NOT EXISTS idx_cov ON events(ts, service, kind, ext, cls, dur)");
        Ejecutar(db, "CREATE INDEX IF NOT EXISTS idx_trace ON events(trace) WHERE trace IS NOT NULL");
        Ejecutar(db, "CREATE INDEX IF NOT EXISTS idx_sess ON events(sess) WHERE sess IS NOT NULL");
    }

    private void CrearEsquema()
    {
        var db = Db;
        Ejecutar(db, "CREATE TABLE IF NOT EXISTS meta(k TEXT PRIMARY KEY, v TEXT)");
        CrearTablaEvents(db);
        CrearIndicesEvents(db);
        foreach (var r in AlmacenConstantes.Tiers)
        {
            Ejecutar(db,
                $"CREATE TABLE IF NOT EXISTS agg_n{r}(b INT, service TEXT, kind TEXT, ext INT, cls INT, n INT, " +
                "sum_dur REAL, max_dur REAL, PRIMARY KEY(b,service,kind,ext,cls)) WITHOUT ROWID");
            Ejecutar(db,
                $"CREATE TABLE IF NOT EXISTS agg_h{r}(b INT, service TEXT, cls INT, bin INT, n INT, " +
                "PRIMARY KEY(b,service,cls,bin)) WITHOUT ROWID");
        }
        // rowid + índice único (NO WITHOUT ROWID): las filas pesan ~4 KB y así el índice (tier,detector,ts) es pequeño.
        Ejecutar(db, "CREATE TABLE IF NOT EXISTS res_samples(id INTEGER PRIMARY KEY, tier INT, detector TEXT, ts REAL, data TEXT)");
        Ejecutar(db, "CREATE UNIQUE INDEX IF NOT EXISTS ux_res ON res_samples(tier,detector,ts)");
        Ejecutar(db,
            "CREATE TABLE IF NOT EXISTS sessions(skey TEXT PRIMARY KEY, wkey TEXT, kind TEXT, user TEXT, company TEXT, " +
            "schema TEXT, full_name TEXT, browser TEXT, b1_version TEXT, user_id TEXT, super_user INT, " +
            "developer_mode INT, timeout_s INT, login_ts REAL, last_seen REAL, ended_at REAL, ended_reason TEXT, " +
            "req_count INT, ext INT, ext_who TEXT)");
        Ejecutar(db, "CREATE INDEX IF NOT EXISTS idx_sessions_seen ON sessions(last_seen)");
        Ejecutar(db, "CREATE TABLE IF NOT EXISTS session_touch(skey TEXT, minute INT, n INT, " +
                     "PRIMARY KEY(skey,minute)) WITHOUT ROWID");
        // Caídas de servicios: un intervalo por (detector, objetivo); t1 NULL = sigue caído. state: down | nodata.
        Ejecutar(db, "CREATE TABLE IF NOT EXISTS avail_iv(id INTEGER PRIMARY KEY, detector TEXT, k TEXT, svc TEXT, " +
                     "label TEXT, state TEXT, t0 REAL, t1 REAL)");
        // Avisos por correo ya decididos (id de intervalo + down|up): evita duplicados al reiniciar el backend.
        Ejecutar(db, "CREATE TABLE IF NOT EXISTS avail_aviso(avail_id INTEGER, tipo TEXT, PRIMARY KEY(avail_id, tipo)) WITHOUT ROWID");
        // Episodios de "High resource usage" ya avisados y aun abiertos (detector + metrica): evita duplicados al reiniciar.
        Ejecutar(db, "CREATE TABLE IF NOT EXISTS usage_aviso(detector TEXT, metric TEXT, PRIMARY KEY(detector, metric)) WITHOUT ROWID");
        Ejecutar(db, "CREATE INDEX IF NOT EXISTS idx_avail_t ON avail_iv(t0, t1)");
        Ejecutar(db, "CREATE INDEX IF NOT EXISTS idx_avail_open ON avail_iv(detector, t1)");
        Ejecutar(db, "INSERT OR REPLACE INTO meta(k,v) VALUES('schema_v',?)",
            AlmacenConstantes.SchemaV.ToString(CultureInfo.InvariantCulture));
        Ejecutar(db, "INSERT OR REPLACE INTO meta(k,v) VALUES('data_v',?)",
            AlmacenConstantes.DataV.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>Copia de seguridad consistente junto al fichero: <c>&lt;db&gt;.bak-&lt;etiqueta&gt;-&lt;fecha&gt;</c>.</summary>
    private string Backup(string etiqueta)
    {
        var sello = DateTimeOffset.FromUnixTimeMilliseconds((long)(Reloj() * 1000)).LocalDateTime
            .ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var destino = $"{Ruta}.bak-{etiqueta}-{sello}";
        Filas(Db, "PRAGMA wal_checkpoint(TRUNCATE)");
        using var salida = Abrir(destino, SqliteOpenMode.ReadWriteCreate);
        Db.BackupDatabase(salida);
        return destino;
    }

    /// <summary>
    /// Esquema viejo (<c>events</c> con <c>data</c> dict JSON, sin cls/agregados) a v2. Copia previa
    /// <c>&lt;db&gt;.bak-pre-v2-&lt;fecha&gt;</c>; los cuerpos y cabeceras antiguos NO se migran.
    /// </summary>
    private void MigrarLegado()
    {
        var db = Db;
        var bak = Backup("pre-v2");
        var cols = Filas(db, "PRAGMA table_info(events)").Select(r => (string)r[1]!).ToHashSet(StringComparer.Ordinal);
        var sel = new[]
        {
            "id", "data", cols.Contains("detector") ? "detector" : "NULL",
            cols.Contains("detector_local_id") ? "detector_local_id" : "NULL",
        };
        var legado = Filas(db, $"SELECT {string.Join(",", sel)} FROM events ORDER BY id");
        Ejecutar(db, "BEGIN IMMEDIATE");
        try
        {
            Ejecutar(db, "ALTER TABLE events RENAME TO events_legacy");
            foreach (var r in Filas(db,
                         "SELECT name FROM sqlite_master WHERE type='index' AND tbl_name='events_legacy' AND sql IS NOT NULL"))
            {
                Ejecutar(db, $"DROP INDEX IF EXISTS \"{(string)r[0]!}\"");
            }
            Ejecutar(db, "COMMIT");
        }
        catch
        {
            Ejecutar(db, "ROLLBACK");
            throw;
        }
        CrearEsquema();
        var items = new List<ItemPut>();
        foreach (var f in legado)
        {
            Evento? ev;
            try
            {
                ev = JsonSerializer.Deserialize<Evento>((string)f[1]!);
            }
            catch (JsonException)
            {
                continue;
            }
            if (ev is null)
            {
                continue;
            }
            var id = (long)f[0]!;
            ev["id"] = id;
            items.Add(new ItemPut(ev, f[2] as string, f[3] as long?, id));
        }
        if (items.Count > 0)
        {
            PutManyBloqueado(items);
        }
        Ejecutar(db, "DROP TABLE events_legacy");
        Ejecutar(db, "PRAGMA auto_vacuum=INCREMENTAL");
        Ejecutar(db, "VACUUM");
        Filas(db, "PRAGMA wal_checkpoint(TRUNCATE)");
        Migrado = new MigracionInfo("legacy", items.Count, Path.GetFileName(bak));
    }
}
