using System.Globalization;
using B1Monitor.Contracts;
using Microsoft.Data.Sqlite;

namespace B1Monitor.Backend.Core.Store;

/// <summary>Qué hizo <see cref="EventStore.PutMany"/> con un evento: nuevo, actualizado (rev+1) o reenvío idéntico.</summary>
public enum EstadoPut
{
    Nuevo,
    Actualizado,
    Duplicado,
}

/// <summary>Resultado de guardar un evento: id global, revisión y qué ocurrió.</summary>
public readonly record struct ResultadoPut(long Id, long Rev, EstadoPut Estado)
{
    /// <summary>El texto del contrato Python: <c>new</c>, <c>upd</c> o <c>dup</c>.</summary>
    public string EstadoTexto => Estado switch
    {
        EstadoPut.Nuevo => "new",
        EstadoPut.Actualizado => "upd",
        _ => "dup",
    };
}

/// <summary>Un evento a guardar con su identidad en el detector (<c>detector</c>, <c>local_id</c>).</summary>
/// <param name="Id">Id global explícito (solo la migración desde el esquema legado lo usa).</param>
public readonly record struct ItemPut(Evento Ev, string? Detector, long? LocalId, long? Id = null);

public sealed partial class EventStore
{
    /// <summary>Columnas e índice de <c>events</c> calculadas desde un evento (<c>_fields</c> del Python).</summary>
    internal readonly record struct CamposFila(
        double? Ts, double? Te, string? Service, string? Kind, long Cls, long Ext, double? Dur,
        string? Url, string? Sess, string? Trace, string Data);

    private sealed class DeltaN
    {
        public long N;
        public double Suma;
        public double Max;
    }

    private sealed class Deltas
    {
        public readonly Dictionary<(long B, string Service, string Kind, int Ext, int Cls), DeltaN>[] N =
            Enumerable.Range(0, AlmacenConstantes.Tiers.Count).Select(_ => new Dictionary<(long, string, string, int, int), DeltaN>()).ToArray();

        public readonly Dictionary<(long B, string Service, int Cls, int Bin), long>[] H =
            Enumerable.Range(0, AlmacenConstantes.Tiers.Count).Select(_ => new Dictionary<(long, string, int, int), long>()).ToArray();
    }

    internal static CamposFila Campos(Evento ev)
    {
        ev.TryGetValue("kind", out var kindObj);
        var kind = kindObj as string;
        ev.TryGetValue("status", out var status);
        var data = AlmacenConstantes.DataKeys.Select(k => ev.TryGetValue(k, out var v) ? v : null).ToList();
        // Las claves añadidas después (err, err_msg, err_via) no alargan la fila si no se usan: las filas antiguas y las nuevas sin error son idénticas.
        while (data.Count > AlmacenConstantes.DataLongitudBase && data[^1] is null)
        {
            data.RemoveAt(data.Count - 1);
        }
        return new CamposFila(
            Real(ev, "ts"), Real(ev, "te"), ev.Texto("service"), kind,
            UtilAlmacen.ClsOf(kind, status), 0, FlotantePython(ev.GetValueOrDefault("dur")),
            UtilAlmacen.RedactUrl(ev.Texto("url")), ev.Texto("sess"), ev.Texto("trace"),
            JsonPython.Codificar(data));
    }

    private static double? Real(Evento ev, string clave) => ev.Real(clave);

    /// <summary><c>float(dur)</c> de Python: números, booleanos y textos numéricos; lo demás (o <c>None</c>) es <c>null</c>.</summary>
    private static double? FlotantePython(object? v) => v switch
    {
        null => null,
        bool b => b ? 1.0 : 0.0,
        string s => double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null,
        long l => l,
        int i => i,
        double d => d,
        float f => f,
        decimal m => (double)m,
        _ => null,
    };

    private static void Acumular(Deltas deltas, double now, double? ts, string? service, string? kind, long ext, long cls,
        double? dur, int sign)
    {
        if (ts is null)
        {
            return;
        }
        var svc = string.IsNullOrEmpty(service) ? "?" : service;
        var knd = string.IsNullOrEmpty(kind) ? "?" : kind;
        var extN = ext != 0 ? 1 : 0;
        for (var i = 0; i < AlmacenConstantes.Tiers.Count; i++)
        {
            var res = AlmacenConstantes.Tiers[i];
            if (res == 60 && ts < now - AlmacenConstantes.Agg60KeepS)
            {
                continue;
            }
            var b = UtilAlmacen.CuboDe(ts.Value, res);
            var k = (b, svc, knd, extN, (int)cls);
            if (!deltas.N[i].TryGetValue(k, out var d))
            {
                d = deltas.N[i][k] = new DeltaN();
            }
            d.N += sign;
            if (dur is { } du)
            {
                d.Suma += sign * du;
                if (sign > 0 && du > d.Max)
                {
                    d.Max = du;
                }
            }
            if (knd == "http" && dur is { } dh)
            {
                var hk = (b, svc, (int)cls, UtilAlmacen.DurBin(dh));
                deltas.H[i][hk] = deltas.H[i].GetValueOrDefault(hk) + sign;
            }
        }
    }

    /// <summary>
    /// Guarda un lote en UNA transacción. Identidad <c>(detector, local_id)</c>: reenvío idéntico = <see cref="EstadoPut.Duplicado"/>
    /// (no cambia nada ni se cuenta dos veces); distinto = misma fila con <c>rev+1</c> y los agregados del evento viejo
    /// restados; sin identidad = siempre fila nueva.
    /// </summary>
    public List<ResultadoPut> PutMany(IEnumerable<(Evento Ev, string? Detector, long? LocalId)> items)
    {
        lock (WLock)
        {
            return PutManyBloqueado(items.Select(i => new ItemPut(i.Ev, i.Detector, i.LocalId)).ToList());
        }
    }

    /// <summary>Un solo evento; la identidad sale de los argumentos o, si faltan, de <c>_detector</c>/<c>_local_id</c> del evento.</summary>
    public long? Put(Evento ev, string? detector = null, long? localId = null)
    {
        var det = !string.IsNullOrEmpty(detector) ? detector : ev.Texto("_detector");
        var lid = localId ?? ev.Entero("_local_id");
        var r = PutMany(new[] { (ev, det, lid) });
        return r.Count > 0 ? r[0].Id : null;
    }

    /// <summary>Escritura real del lote. El llamador debe tener <see cref="EventStore.WLock"/>.</summary>
    internal List<ResultadoPut> PutManyBloqueado(IReadOnlyList<ItemPut> items)
    {
        var db = Db;
        var now = Reloj();
        var deltas = new Deltas();
        var salida = new List<ResultadoPut>(items.Count);
        Ejecutar(db, "BEGIN IMMEDIATE");
        try
        {
            using var selViejo = Comando(db,
                "SELECT id,rev,ts,te,service,kind,cls,ext,dur,url,sess,trace,data FROM events " +
                "WHERE detector=? AND detector_local_id=?", string.Empty, 0L);
            foreach (var it in items)
            {
                salida.Add(GuardarUno(db, selViejo, it, now, deltas));
            }
            AplicarDeltas(db, deltas);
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
        return salida;
    }

    private ResultadoPut GuardarUno(SqliteConnection db, SqliteCommand selViejo, ItemPut it, double now, Deltas deltas)
    {
        var f = Campos(it.Ev);
        var det = it.Detector;
        object?[]? viejo = null;
        if (!string.IsNullOrEmpty(det) && it.LocalId is not null)
        {
            selViejo.Parameters["$p0"].Value = det;
            selViejo.Parameters["$p1"].Value = it.LocalId.Value;
            using var rd = selViejo.ExecuteReader();
            if (rd.Read())
            {
                viejo = new object?[rd.FieldCount];
                for (var i = 0; i < viejo.Length; i++)
                {
                    viejo[i] = rd.IsDBNull(i) ? null : rd.GetValue(i);
                }
            }
        }
        if (viejo is not null)
        {
            var id = (long)viejo[0]!;
            var revViejo = (long)viejo[1]!;
            var igual = Igual(viejo[2], f.Ts) && Igual(viejo[3], f.Te) && Equals(viejo[4], f.Service)
                        && Equals(viejo[5], f.Kind) && Equals(viejo[6], f.Cls) && Equals(viejo[7], f.Ext)
                        && Igual(viejo[8], f.Dur) && Equals(viejo[9], f.Url) && Equals(viejo[10], f.Sess)
                        && Equals(viejo[11], f.Trace) && Equals(viejo[12], f.Data);
            if (igual)
            {
                return new ResultadoPut(id, revViejo, EstadoPut.Duplicado);
            }
            var rev = revViejo + 1;
            Ejecutar(db,
                "UPDATE events SET rev=?, ts=?, te=?, service=?, kind=?, cls=?, ext=?, dur=?, url=?, " +
                "sess=?, trace=?, data=? WHERE id=?",
                rev, f.Ts, f.Te, f.Service, f.Kind, f.Cls, f.Ext, f.Dur, f.Url, f.Sess, f.Trace, f.Data, id);
            Acumular(deltas, now, viejo[2] as double?, viejo[4] as string, viejo[5] as string, (long)viejo[7]!,
                (long)viejo[6]!, viejo[8] as double?, -1);
            Acumular(deltas, now, f.Ts, f.Service, f.Kind, f.Ext, f.Cls, f.Dur, +1);
            return new ResultadoPut(id, rev, EstadoPut.Actualizado);
        }
        long nuevoId;
        if (it.Id is { } idExplicito)
        {
            Ejecutar(db,
                "INSERT INTO events(id,rev,ts,te,service,kind,cls,ext,dur,url,sess,trace,detector," +
                "detector_local_id,data) VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)",
                idExplicito, 1L, f.Ts, f.Te, f.Service, f.Kind, f.Cls, f.Ext, f.Dur, f.Url, f.Sess, f.Trace, det,
                it.LocalId, f.Data);
            nuevoId = idExplicito;
        }
        else
        {
            Ejecutar(db,
                "INSERT INTO events(rev,ts,te,service,kind,cls,ext,dur,url,sess,trace,detector," +
                "detector_local_id,data) VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?)",
                1L, f.Ts, f.Te, f.Service, f.Kind, f.Cls, f.Ext, f.Dur, f.Url, f.Sess, f.Trace, det, it.LocalId, f.Data);
            nuevoId = (long)(Filas(db, "SELECT last_insert_rowid()")[0][0]!);
        }
        Acumular(deltas, now, f.Ts, f.Service, f.Kind, f.Ext, f.Cls, f.Dur, +1);
        return new ResultadoPut(nuevoId, 1, EstadoPut.Nuevo);
    }

    private static bool Igual(object? guardado, double? nuevo) =>
        guardado is null ? nuevo is null : nuevo is { } n && guardado is double d && d == n;

    private static void AplicarDeltas(SqliteConnection db, Deltas deltas)
    {
        for (var i = 0; i < AlmacenConstantes.Tiers.Count; i++)
        {
            var res = AlmacenConstantes.Tiers[i];
            foreach (var (k, v) in deltas.N[i])
            {
                if (v.N == 0 && v.Suma == 0)
                {
                    continue;
                }
                Ejecutar(db,
                    $"INSERT INTO agg_n{res}(b,service,kind,ext,cls,n,sum_dur,max_dur) VALUES(?,?,?,?,?,?,?,?) " +
                    "ON CONFLICT(b,service,kind,ext,cls) DO UPDATE SET n=n+excluded.n, " +
                    "sum_dur=sum_dur+excluded.sum_dur, max_dur=MAX(max_dur,excluded.max_dur)",
                    k.B, k.Service, k.Kind, (long)k.Ext, (long)k.Cls, v.N, v.Suma, v.Max);
            }
            foreach (var (k, v) in deltas.H[i])
            {
                if (v == 0)
                {
                    continue;
                }
                Ejecutar(db,
                    $"INSERT INTO agg_h{res}(b,service,cls,bin,n) VALUES(?,?,?,?,?) " +
                    "ON CONFLICT(b,service,cls,bin) DO UPDATE SET n=n+excluded.n",
                    k.B, k.Service, (long)k.Cls, (long)k.Bin, v);
            }
        }
    }
}
