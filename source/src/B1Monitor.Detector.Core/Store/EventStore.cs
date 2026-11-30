using B1Monitor.Contracts;
using Microsoft.Data.Sqlite;

namespace B1Monitor.Detector.Core.Store;

/// <summary>Cursor de entrega y pérdidas confirmadas de la cola durable.</summary>
public readonly record struct EstadisticasPurga(long LastPushedId, long PurgedUnackedTotal);

/// <summary>
/// Almacén durable de eventos completos del detector (detalle bajo demanda) y COLA DURABLE del pusher.
/// SQLite en WAL; upsert por id; purga FIFO al superar <c>maxEvents</c>. <c>last_pushed_id</c> y
/// <c>purged_unacked_total</c> viven en la tabla <c>kv</c> (mismo esquema que el detector Python: una BD creada por
/// uno la abre el otro).
/// </summary>
public sealed class EventStore : IDisposable
{
    private readonly object _cerrojo = new();
    private readonly SqliteConnection _db;
    private int _puts;
    private bool _cerrada;

    public string Ruta { get; }

    public int MaxEvents { get; }

    public EventStore(string ruta, int maxEvents = 15000)
    {
        Ruta = ruta;
        MaxEvents = Math.Max(100, maxEvents <= 0 ? 15000 : maxEvents);
        var carpeta = Path.GetDirectoryName(Path.GetFullPath(ruta));
        if (!string.IsNullOrEmpty(carpeta))
        {
            Directory.CreateDirectory(carpeta);
        }
        _db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = ruta,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString());
        _db.Open();
        Ejecutar("PRAGMA journal_mode=WAL");
        Ejecutar("PRAGMA synchronous=NORMAL");
        Ejecutar("PRAGMA temp_store=MEMORY");
        Ejecutar("""
                 CREATE TABLE IF NOT EXISTS events (
                     id INTEGER PRIMARY KEY,
                     rev INTEGER NOT NULL DEFAULT 0,
                     ts REAL,
                     data TEXT NOT NULL
                 )
                 """);
        Ejecutar("CREATE INDEX IF NOT EXISTS idx_events_ts ON events(ts)");
        Ejecutar("CREATE TABLE IF NOT EXISTS kv (key TEXT PRIMARY KEY, value TEXT)");
    }

    // ------------------------------------------------------------------ cola de envío (pusher)
    public long GetLastPushedId()
    {
        lock (_cerrojo)
        {
            return KvGet("last_pushed_id");
        }
    }

    public void SetLastPushedId(long id)
    {
        lock (_cerrojo)
        {
            KvSet("last_pushed_id", id);
        }
    }

    public EstadisticasPurga GetPurgeStats()
    {
        lock (_cerrojo)
        {
            return new EstadisticasPurga(KvGet("last_pushed_id"), KvGet("purged_unacked_total"));
        }
    }

    /// <summary>Eventos con id &gt; <paramref name="lastPushedId"/> (aún sin confirmar por el backend), ascendente.</summary>
    public List<Evento> PendingSince(long lastPushedId, int limit = 500)
    {
        var lim = Math.Clamp(limit == 0 ? 500 : limit, 1, 5000);
        var filas = new List<string>();
        lock (_cerrojo)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT data FROM events WHERE id > $id ORDER BY id ASC LIMIT $lim";
            cmd.Parameters.AddWithValue("$id", lastPushedId);
            cmd.Parameters.AddWithValue("$lim", lim);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                filas.Add(r.GetString(0));
            }
        }
        return Decodificar(filas);
    }

    /// <summary>id -&gt; evento completo para los ids pedidos (los que ya no existan se omiten).</summary>
    public Dictionary<long, Evento> GetMany(IEnumerable<long> ids)
    {
        var todos = ids.ToList();
        var salida = new Dictionary<long, Evento>();
        for (var k = 0; k < todos.Count; k += 500)
        {
            var trozo = todos.Skip(k).Take(500).ToList();
            var filas = new List<(long Id, string Data)>();
            lock (_cerrojo)
            {
                using var cmd = _db.CreateCommand();
                cmd.CommandText = "SELECT id, data FROM events WHERE id IN (" +
                                  string.Join(",", trozo.Select((_, i) => "$p" + i)) + ")";
                for (var i = 0; i < trozo.Count; i++)
                {
                    cmd.Parameters.AddWithValue("$p" + i, trozo[i]);
                }
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    filas.Add((r.GetInt64(0), r.GetString(1)));
                }
            }
            foreach (var (id, data) in filas)
            {
                var ev = Decodificar(data);
                if (ev is not null)
                {
                    salida[id] = ev;
                }
            }
        }
        return salida;
    }

    /// <summary>
    /// ids de http aún <c>pending</c> empezados desde <paramref name="sinceTs"/> y con id &lt;= <paramref name="upToId"/>
    /// (ya empujados): permite al pusher retomar la vigilancia de http en curso tras reiniciar el detector.
    /// </summary>
    public List<long> RecentPendingHttp(double sinceTs, long upToId)
    {
        var filas = new List<(long Id, string Data)>();
        lock (_cerrojo)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT id, data FROM events WHERE ts >= $ts AND id <= $id ORDER BY id";
            cmd.Parameters.AddWithValue("$ts", sinceTs);
            cmd.Parameters.AddWithValue("$id", upToId);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                filas.Add((r.GetInt64(0), r.GetString(1)));
            }
        }
        var salida = new List<long>();
        foreach (var (id, data) in filas)
        {
            if (!data.Contains("\"state\":\"pending\"", StringComparison.Ordinal))
            {
                continue;
            }
            var ev = Decodificar(data);
            if (ev is { Kind: "http", State: "pending" })
            {
                salida.Add(id);
            }
        }
        return salida;
    }

    // ------------------------------------------------------------------ escritura y lectura
    /// <summary>Inserta o actualiza el evento (sin campos internos «_»). Cada 64 escrituras purga el exceso.</summary>
    public void Put(Evento ev)
    {
        var limpio = ev.SinInternos();
        var id = limpio.Entero("id");
        if (id is null)
        {
            return;
        }
        var datos = System.Text.Encoding.UTF8.GetString(JsonContrato.Serializar(limpio));
        lock (_cerrojo)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "INSERT INTO events(id, rev, ts, data) VALUES($id,$rev,$ts,$data) " +
                              "ON CONFLICT(id) DO UPDATE SET rev=excluded.rev, ts=excluded.ts, data=excluded.data";
            cmd.Parameters.AddWithValue("$id", id.Value);
            cmd.Parameters.AddWithValue("$rev", limpio.Entero("rev") ?? 0);
            cmd.Parameters.AddWithValue("$ts", limpio.Real("ts") is { } ts ? ts : DBNull.Value);
            cmd.Parameters.AddWithValue("$data", datos);
            cmd.ExecuteNonQuery();
            _puts++;
            if (_puts % 64 == 0)
            {
                PurgarBloqueado();
            }
        }
    }

    public Evento? Get(long id)
    {
        string? datos = null;
        lock (_cerrojo)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT data FROM events WHERE id=$id";
            cmd.Parameters.AddWithValue("$id", id);
            datos = cmd.ExecuteScalar() as string;
        }
        return datos is null ? null : Decodificar(datos);
    }

    public void Clear()
    {
        lock (_cerrojo)
        {
            Ejecutar("DELETE FROM events");
            _puts = 0;
        }
    }

    public int Count()
    {
        lock (_cerrojo)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM events";
            return Convert.ToInt32(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    /// <summary>
    /// Mayor id ya persistido, o 0. Reanuda el contador de ids tras un reinicio: si volvieran a empezar en 1, el pusher
    /// (que guarda <c>last_pushed_id</c> en esta misma base) dejaría de ver eventos nuevos como pendientes.
    /// </summary>
    public long MaxId()
    {
        lock (_cerrojo)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT MAX(id) FROM events";
            var v = cmd.ExecuteScalar();
            return v is null or DBNull ? 0 : Convert.ToInt64(v, System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    public List<Evento> ExportRecent(int limit = 4000)
    {
        var filas = new List<string>();
        lock (_cerrojo)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT data FROM events ORDER BY id DESC LIMIT $lim";
            cmd.Parameters.AddWithValue("$lim", Math.Max(1, limit));
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                filas.Add(r.GetString(0));
            }
        }
        filas.Reverse();
        return Decodificar(filas);
    }

    public void Dispose()
    {
        lock (_cerrojo)
        {
            if (_cerrada)
            {
                return;
            }
            _cerrada = true;
            _db.Dispose();
        }
    }

    // ------------------------------------------------------------------ interno
    private void PurgarBloqueado()
    {
        long n;
        using (var cmd = _db.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(*) FROM events";
            n = Convert.ToInt64(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
        }
        if (n <= MaxEvents)
        {
            return;
        }
        var sobran = n - MaxEvents;
        var ultimoEmpujado = KvGet("last_pushed_id");
        long sinConfirmar;
        using (var cmd = _db.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(*) FROM (SELECT id FROM events ORDER BY id ASC LIMIT $n) WHERE id > $ack";
            cmd.Parameters.AddWithValue("$n", sobran);
            cmd.Parameters.AddWithValue("$ack", ultimoEmpujado);
            sinConfirmar = Convert.ToInt64(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
        }
        if (sinConfirmar > 0)
        {
            KvSet("purged_unacked_total", KvGet("purged_unacked_total") + sinConfirmar);
        }
        using var del = _db.CreateCommand();
        del.CommandText = "DELETE FROM events WHERE id IN (SELECT id FROM events ORDER BY id ASC LIMIT $n)";
        del.Parameters.AddWithValue("$n", sobran);
        del.ExecuteNonQuery();
    }

    private long KvGet(string clave)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT value FROM kv WHERE key=$k";
        cmd.Parameters.AddWithValue("$k", clave);
        return cmd.ExecuteScalar() is string s && long.TryParse(s, System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out var v)
            ? v
            : 0;
    }

    private void KvSet(string clave, long valor)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "INSERT INTO kv(key, value) VALUES($k,$v) ON CONFLICT(key) DO UPDATE SET value=excluded.value";
        cmd.Parameters.AddWithValue("$k", clave);
        cmd.Parameters.AddWithValue("$v", valor.ToString(System.Globalization.CultureInfo.InvariantCulture));
        cmd.ExecuteNonQuery();
    }

    private void Ejecutar(string sql)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static Evento? Decodificar(string json)
    {
        try
        {
            return JsonContrato.Leer<Evento>(System.Text.Encoding.UTF8.GetBytes(json));
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private static List<Evento> Decodificar(IEnumerable<string> filas)
    {
        var salida = new List<Evento>();
        foreach (var f in filas)
        {
            if (Decodificar(f) is { } ev)
            {
                salida.Add(ev);
            }
        }
        return salida;
    }
}
