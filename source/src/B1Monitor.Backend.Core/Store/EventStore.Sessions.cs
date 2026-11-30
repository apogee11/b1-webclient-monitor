using B1Monitor.Backend.Core.Sessions;
using Microsoft.Data.Sqlite;

namespace B1Monitor.Backend.Core.Store;

public sealed partial class EventStore
{
    private static readonly string[] ColumnasSesion =
    [
        "skey", "wkey", "kind", "user", "company", "schema", "full_name", "browser", "b1_version", "user_id", "super_user",
        "developer_mode", "timeout_s", "login_ts", "last_seen", "ended_at", "ended_reason", "req_count", "ext", "ext_who",
    ];

    /// <summary>
    /// Escribe filas de <c>sessions</c> (upsert por <c>skey</c>; <c>login_ts</c> se conserva) y suma los toques por minuto
    /// de <c>session_touch</c>, todo en una transacción. Es el destino del <c>Drain()</c> de <see cref="SessionTracker"/>.
    /// </summary>
    public void SessionsWrite(IEnumerable<IReadOnlyDictionary<string, object?>> rows,
        IReadOnlyCollection<(string Skey, long Minute, long N)> touches)
    {
        var filas = rows.ToList();
        if (filas.Count == 0 && touches.Count == 0)
        {
            return;
        }
        lock (WLock)
        {
            var db = Db;
            Ejecutar(db, "BEGIN IMMEDIATE");
            try
            {
                foreach (var r in filas)
                {
                    var args = ColumnasSesion.Select(c => ParaSql(r.GetValueOrDefault(c))).ToArray();
                    Ejecutar(db,
                        "INSERT INTO sessions(skey,wkey,kind,user,company,schema,full_name,browser,b1_version,user_id," +
                        "super_user,developer_mode,timeout_s,login_ts,last_seen,ended_at,ended_reason,req_count,ext,ext_who) " +
                        "VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?) ON CONFLICT(skey) DO UPDATE SET wkey=excluded.wkey, " +
                        "user=excluded.user, company=excluded.company, schema=excluded.schema, full_name=excluded.full_name, " +
                        "browser=excluded.browser, b1_version=excluded.b1_version, user_id=excluded.user_id, " +
                        "super_user=excluded.super_user, developer_mode=excluded.developer_mode, " +
                        "timeout_s=excluded.timeout_s, last_seen=excluded.last_seen, ended_at=excluded.ended_at, " +
                        "ended_reason=excluded.ended_reason, req_count=excluded.req_count, ext=excluded.ext, " +
                        "ext_who=excluded.ext_who", args);
                }
                foreach (var (skey, minute, n) in touches)
                {
                    Ejecutar(db,
                        "INSERT INTO session_touch(skey,minute,n) VALUES(?,?,?) " +
                        "ON CONFLICT(skey,minute) DO UPDATE SET n=n+excluded.n", skey, minute, n);
                }
                Ejecutar(db, "COMMIT");
            }
            catch
            {
                if (EnTransaccion(db))
                {
                    Ejecutar(db, "ROLLBACK");
                }
                throw;
            }
        }
    }

    /// <summary>Atajo: vuelca el <c>Drain()</c> de un tracker.</summary>
    public void SessionsWrite((List<Dictionary<string, object?>> Rows, List<(string Skey, long Minute, long N)> Touches) drenado) =>
        SessionsWrite(drenado.Rows, drenado.Touches);

    /// <summary>Sesiones con <c>last_seen &gt;= sinceTs</c> (para <see cref="SessionTracker.Restore"/> al arrancar).</summary>
    public List<Dictionary<string, object?>> SessionsLoadRecent(double sinceTs)
    {
        using var lector = PrestarLector();
        return FilasConNombre(lector.Conn, "SELECT * FROM sessions WHERE last_seen>=?", sinceTs);
    }

    /// <summary>
    /// Filas de sesiones tal como estaban en el instante <paramref name="t"/>: <c>last_seen</c> y <c>req_count</c> se
    /// reconstruyen de <c>session_touch</c> (resolución de 1 minuto); una sesión sin ningún toque hasta t no aparece.
    /// </summary>
    public List<Dictionary<string, object?>> SessionsAt(double t, double windowS = 86400)
    {
        var m = (long)PyUtil.FloorDiv(t, 60);
        List<Dictionary<string, object?>> rows;
        using (var lector = PrestarLector())
        {
            rows = FilasConNombre(lector.Conn,
                "SELECT s.*, (SELECT MAX(minute) FROM session_touch x WHERE x.skey=s.skey AND x.minute<=?) lm, " +
                "(SELECT SUM(n) FROM session_touch x WHERE x.skey=s.skey AND x.minute<=?) cnt " +
                "FROM sessions s WHERE s.login_ts<=? AND s.last_seen>=?", m, m, t, t - windowS);
        }
        var salida = new List<Dictionary<string, object?>>();
        foreach (var d in rows)
        {
            var lm = d["lm"];
            var cnt = d["cnt"];
            d.Remove("lm");
            d.Remove("cnt");
            if (lm is null)
            {
                continue;
            }
            var ls = Convert.ToDouble(d["last_seen"], System.Globalization.CultureInfo.InvariantCulture);
            var lmin = Convert.ToInt64(lm, System.Globalization.CultureInfo.InvariantCulture);
            d["last_seen"] = (long)PyUtil.FloorDiv(ls, 60) == lmin ? Math.Min(ls, t) : Math.Min(lmin * 60 + 59.9, t);
            d["req_count"] = cnt is null ? 0L : Convert.ToInt64(cnt, System.Globalization.CultureInfo.InvariantCulture);
            var ended = d["ended_at"];
            var motivo = d["ended_reason"] as string;
            if (!string.IsNullOrEmpty(motivo) && ended is not null
                && Convert.ToDouble(ended, System.Globalization.CultureInfo.InvariantCulture) <= t)
            {
                // sigue cerrada en t
            }
            else
            {
                d["ended_reason"] = null;
                d["ended_at"] = null;
            }
            salida.Add(d);
        }
        return salida;
    }

    private static object? ParaSql(object? v) => v switch
    {
        bool b => b ? 1L : 0L,
        int i => (long)i,
        float f => (double)f,
        _ => v,
    };

    /// <summary>Todas las filas como diccionarios en orden de columnas (el <c>sqlite3.Row</c> de Python).</summary>
    private static List<Dictionary<string, object?>> FilasConNombre(SqliteConnection db, string sql, params object?[] args)
    {
        using var cmd = Comando(db, sql, args);
        using var rd = cmd.ExecuteReader();
        var res = new List<Dictionary<string, object?>>();
        while (rd.Read())
        {
            var fila = new Dictionary<string, object?>(rd.FieldCount, StringComparer.Ordinal);
            for (var i = 0; i < rd.FieldCount; i++)
            {
                fila[rd.GetName(i)] = rd.IsDBNull(i) ? null : rd.GetValue(i);
            }
            res.Add(fila);
        }
        return res;
    }
}
