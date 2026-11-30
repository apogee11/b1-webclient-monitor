using System.Globalization;
using System.Text.Json;
using B1Monitor.Contracts;

namespace B1Monitor.Backend.Core.Store;

public sealed partial class EventStore
{
    /// <summary>Columnas que leen todas las consultas de eventos (el orden lo da <see cref="ResumenDict"/>).</summary>
    internal const string SelEvento = "id,rev,ts,te,service,kind,ext,dur,url,sess,trace,data";

    /// <summary>El array <c>data</c> de una fila; vacío si el texto no es un array JSON válido.</summary>
    private static List<object?> LeerData(string? data)
    {
        if (data is null)
        {
            return new List<object?>();
        }
        try
        {
            using var doc = JsonDocument.Parse(data);
            return doc.RootElement.ValueKind == JsonValueKind.Array
                ? (List<object?>)ValorJson.Convertir(doc.RootElement)!
                : new List<object?>();
        }
        catch (JsonException)
        {
            return new List<object?>();
        }
    }

    private static Dictionary<string, object?> Base(object?[] fila)
    {
        // eid, rev, ts, te, service, kind, ext, dur, url, sess, trace, data
        var d = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = fila[0], ["rev"] = fila[1], ["ts"] = fila[2], ["te"] = fila[3], ["service"] = fila[4],
            ["kind"] = fila[5], ["url"] = fila[8], ["dur"] = fila[7], ["trace"] = fila[10], ["sess"] = fila[9],
        };
        var arr = LeerData(fila[11] as string);
        var n = Math.Min(arr.Count, AlmacenConstantes.DataKeys.Count);
        for (var i = 0; i < n; i++)
        {
            d[AlmacenConstantes.DataKeys[i]] = arr[i];
        }
        return d;
    }

    /// <summary>Fila de <c>events</c> como evento (sin los campos nulos); <paramref name="urlMax"/> recorta la URL.</summary>
    internal static Evento ResumenDict(object?[] fila, int? urlMax = null)
    {
        var d = Base(fila);
        if (urlMax is { } max and > 0 && d["url"] is string u && u.Length > max)
        {
            d["url"] = UtilAlmacen.RecortarPuntosDeCodigo(u, max);
        }
        var ev = new Evento();
        foreach (var kv in d)
        {
            if (kv.Value is not null)
            {
                ev[kv.Key] = kv.Value;
            }
        }
        return ev;
    }

    /// <summary>Fila de <c>events</c> como lista alineada con <see cref="SummaryKeys.Todas"/> (<c>null</c> si falta), URL recortada.</summary>
    internal static List<object?> ResumenFila(object?[] fila, int urlMax = AlmacenConstantes.UrlSummaryMax)
    {
        var d = Base(fila);
        if (urlMax > 0 && d["url"] is string u && u.Length > urlMax)
        {
            d["url"] = UtilAlmacen.RecortarPuntosDeCodigo(u, urlMax);
        }
        return SummaryKeys.Todas.Select(k => d.GetValueOrDefault(k)).ToList();
    }

    /// <summary>Un evento por id global, con <c>detail_stripped</c> (el detalle completo vive en el detector); <c>null</c> si no existe.</summary>
    public Evento? Get(long id)
    {
        List<object?[]> filas;
        using (var l = PrestarLector())
        {
            filas = Filas(l.Conn, $"SELECT {SelEvento} FROM events WHERE id=?", id);
        }
        if (filas.Count == 0)
        {
            return null;
        }
        var d = ResumenDict(filas[0]);
        d["detail_stripped"] = true;
        return d;
    }

    /// <summary>Los últimos <paramref name="limit"/> eventos por id, de más viejo a más nuevo.</summary>
    public List<Evento> ExportRecent(int limit = 4000)
    {
        List<object?[]> filas;
        using (var l = PrestarLector())
        {
            filas = Filas(l.Conn, $"SELECT {SelEvento} FROM events ORDER BY id DESC LIMIT ?", (long)Math.Max(1, limit));
        }
        filas.Reverse();
        return filas.Select(f => ResumenDict(f)).ToList();
    }

    /// <summary>
    /// Para <c>Last-Event-ID</c>: eventos con id &gt; <paramref name="lastId"/> y, además, los de los últimos
    /// <paramref name="recentS"/> s previos al ts de <paramref name="lastId"/> (capturan pending a done de eventos
    /// empezados poco antes de cortarse la conexión). Devuelve las filas en orden de <see cref="SummaryKeys.Todas"/>,
    /// si hay más de <paramref name="limit"/> (hueco) y el id máximo.
    /// </summary>
    public (List<List<object?>> Filas, bool Hueco, long MaxId) RowsAfterId(long lastId, int limit = 5000, double recentS = 120)
    {
        limit = Math.Max(1, limit);
        List<object?[]> todas;
        bool hueco;
        using (var l = PrestarLector())
        {
            var db = l.Conn;
            var rows = Filas(db, $"SELECT {SelEvento} FROM events WHERE id>? ORDER BY id LIMIT ?", lastId, (long)limit + 1);
            hueco = rows.Count > limit;
            rows = rows.Take(limit).ToList();
            var ids = rows.Select(r => (long)r[0]!).ToHashSet();
            var extra = new List<object?[]>();
            if (!hueco)
            {
                var t = Filas(db, "SELECT ts FROM events WHERE id<=? ORDER BY id DESC LIMIT 1", lastId);
                if (t.Count > 0 && t[0][0] is double ts)
                {
                    extra = Filas(db, $"SELECT {SelEvento} FROM events WHERE ts>=? AND id<=? ORDER BY id LIMIT ?",
                            ts - recentS, lastId, (long)limit)
                        .Where(r => !ids.Contains((long)r[0]!)).ToList();
                }
            }
            todas = extra.Concat(rows).ToList();
        }
        var mx = todas.Count > 0 ? todas.Max(r => (long)r[0]!) : lastId;
        return (todas.Select(r => ResumenFila(r)).ToList(), hueco, mx);
    }

    /// <summary>Mayor id asignado alguna vez (no se reutiliza tras borrar); 0 si nunca hubo eventos.</summary>
    public long MaxId()
    {
        using var l = PrestarLector();
        var r = Filas(l.Conn, "SELECT seq FROM sqlite_sequence WHERE name='events'");
        return r.Count > 0 ? Convert.ToInt64(r[0][0], CultureInfo.InvariantCulture) : 0;
    }

    /// <summary>Número de filas de <c>events</c>.</summary>
    public long Count()
    {
        using var l = PrestarLector();
        return Convert.ToInt64(Filas(l.Conn, "SELECT COUNT(*) FROM events")[0][0], CultureInfo.InvariantCulture);
    }
}
