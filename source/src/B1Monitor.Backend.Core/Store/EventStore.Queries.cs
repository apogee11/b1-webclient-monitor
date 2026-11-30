using System.Diagnostics;
using System.Globalization;
using B1Monitor.Contracts;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace B1Monitor.Backend.Core.Store;

public sealed partial class EventStore
{
    private const int SqliteInterrupt = 9;
    private const int ProgresoCadaInstruccionesVentana = 10000;
    private const double PresupuestoSeries = 30.0;
    private const double PresupuestoConteo = 3.0;
    private static readonly string[] ClavesClase = ["2", "3", "4", "5", "0"];
    private static readonly string[] EsquemaMin = ["id", "ts", "te", "service", "kind", "status", "dur"];

    // ------------------------------------------------------------------ query_range / timeline (compat)

    /// <summary>
    /// Histórico paginado (<c>GET /api/events</c> del backend). Siempre recortado por el suelo de retención.
    /// Claves: <c>page, page_size, total, total_exact, total_pages, items</c> (<c>total</c> = -1 si no se pudo contar a tiempo).
    /// </summary>
    public Dictionary<string, object?> QueryRange(double? fromTs = null, double? toTs = null, string? service = null,
        long? status = null, string? kind = null, int? page = 1, int? pageSize = 50, string? order = "asc")
    {
        var pg = Math.Max(1, page is null or 0 ? 1 : page.Value);
        var ps = Math.Max(1, Math.Min(pageSize is null or 0 ? 50 : pageSize.Value, 2000));
        var desc = string.Equals(string.IsNullOrEmpty(order) ? "asc" : order, "desc", StringComparison.OrdinalIgnoreCase);
        var floor = RetentionFloor();
        var lo = fromTs is { } f ? Math.Max(f, floor) : floor;
        var w = new List<string> { "ts>=?" };
        var a = new List<object?> { lo };
        if (toTs is { } hasta)
        {
            w.Add("ts<=?");
            a.Add(hasta);
        }
        if (!string.IsNullOrEmpty(service))
        {
            w.Add("service=?");
            a.Add(service);
        }
        if (!string.IsNullOrEmpty(kind))
        {
            w.Add("kind=?");
            a.Add(kind);
        }
        if (status is { } st)
        {
            w.Add("cls=?");
            a.Add(st >= 100 ? st / 100 : st);
        }
        var wsql = string.Join(" AND ", w);
        long? total = null;
        var exact = false;
        List<object?[]> rows;
        using (var l = PrestarLector(PresupuestoConteo))
        {
            try
            {
                total = Convert.ToInt64(Filas(l.Conn, "SELECT COUNT(*) FROM events WHERE " + wsql, a.ToArray())[0][0], CultureInfo.InvariantCulture);
                exact = true;
            }
            catch (SqliteException)
            {
                total = null;
            }
            var o = desc ? "DESC" : "ASC";
            var args = a.Concat([(object?)(long)ps, (long)(pg - 1) * ps]).ToArray();
            rows = Filas(l.Conn, $"SELECT {SelEvento} FROM events WHERE {wsql} ORDER BY ts {o}, id {o} LIMIT ? OFFSET ?", args);
        }
        IEnumerable<Evento> items = rows.Select(r => ResumenDict(r));
        if (status is >= 100)
        {
            items = items.Where(i => i.TryGetValue("status", out var v) && v is long or double && Convert.ToDouble(v, CultureInfo.InvariantCulture) == status);
        }
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["page"] = (long)pg,
            ["page_size"] = (long)ps,
            ["total"] = total ?? -1L,
            ["total_exact"] = exact,
            ["total_pages"] = total is > 0 ? Math.Max(1L, (total.Value + ps - 1) / ps) : 1L,
            ["items"] = items.ToList(),
        };
    }

    /// <summary>
    /// Conteo por cubos de <paramref name="resolutionSeconds"/> (<c>GET /api/timeline</c>): una lista de
    /// <c>{bucket_start, count, by_service}</c> en orden de cubo. Usa un agregado si la resolución lo permite.
    /// </summary>
    public List<Dictionary<string, object?>> TimelineBuckets(double? fromTs, double? toTs, int? resolutionSeconds = 60)
    {
        var res = Math.Max(1, resolutionSeconds is null or 0 ? 60 : resolutionSeconds.Value);
        var now = Reloj();
        var floor = RetentionFloor(now);
        var lo = fromTs is { } f ? Math.Max(f, floor) : floor;
        var hi = toTs ?? now;
        if (hi <= lo)
        {
            return [];
        }
        int? tier = null;
        foreach (var t in AlmacenConstantes.Tiers.Reverse())
        {
            if (res % t == 0 && t <= res && (t != 60 || lo >= now - AlmacenConstantes.Agg60KeepS))
            {
                tier = t;
                break;
            }
        }
        var cubos = new Dictionary<long, Dictionary<string, object?>>();
        var orden = new List<long>();
        List<(long B, string? Servicio, long N)> filas = [];
        using (var l = PrestarLector())
        {
            if (tier is { } ti)
            {
                foreach (var r in Filas(l.Conn,
                             $"SELECT b, service, SUM(n) FROM agg_n{ti} WHERE b>=? AND b<? GROUP BY b, service ORDER BY b",
                             (long)Math.Floor(lo / ti), (long)Math.Ceiling(hi / ti)))
                {
                    filas.Add((DivEntera((long)r[0]! * ti, res), r[1] as string, (long)r[2]!));
                }
            }
            else
            {
                foreach (var r in Filas(l.Conn,
                             "SELECT CAST(ts/? AS INTEGER) b, service, COUNT(*) FROM events WHERE ts>=? AND ts<=? GROUP BY b, service ORDER BY b",
                             (long)res, lo, hi))
                {
                    filas.Add(((long)r[0]!, r[1] as string, (long)r[2]!));
                }
            }
        }
        foreach (var (b, servicio, n) in filas)
        {
            if (!cubos.TryGetValue(b, out var e))
            {
                e = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["bucket_start"] = b * res,
                    ["count"] = 0L,
                    ["by_service"] = new Dictionary<string, object?>(StringComparer.Ordinal),
                };
                cubos[b] = e;
                orden.Add(b);
            }
            e["count"] = (long)e["count"]! + n;
            var porServicio = (Dictionary<string, object?>)e["by_service"]!;
            var clave = string.IsNullOrEmpty(servicio) ? "?" : servicio;
            porServicio[clave] = (porServicio.TryGetValue(clave, out var previo) ? (long)previo! : 0L) + n;
        }
        return orden.Select(b => cubos[b]).ToList();
    }

    // ------------------------------------------------------------------ series (gráfica)

    private static int? ElegirTier(long r, double frm, double now)
    {
        foreach (var t in AlmacenConstantes.Tiers.Reverse())
        {
            if (r % t == 0 && t <= r && (t != 60 || frm >= now - AlmacenConstantes.Agg60KeepS))
            {
                return t;
            }
        }
        return null;
    }

    private static int ResolucionAuto(double span, int maxPoints)
    {
        foreach (var x in AlmacenConstantes.ResChoices)
        {
            if (span / x <= maxPoints)
            {
                return x;
            }
        }
        return AlmacenConstantes.ResChoices[^1];
    }

    /// <summary>
    /// Serie temporal para la gráfica «Actividad»: conteos por clase de estado (<c>counts</c>, claves "2","3","4","5","0") y
    /// p95 de latencia por cubo. Lee de los agregados (<c>agg60/600/3600</c>) o de <c>events</c> si la ventana es corta o el
    /// filtro no es agregable. <paramref name="res"/> es <c>auto</c> (o vacío) o los segundos del cubo, que se ajustan a
    /// <see cref="AlmacenConstantes.ResChoices"/>. Lanza <see cref="ConsultaInvalidaException"/> si los parámetros no valen.
    /// </summary>
    public Dictionary<string, object?> Series(double frm, double? to = null, int? maxPoints = 600, string? res = "auto",
        Filters? flt = null, double? since = null, double? now = null, bool latencia = false)
    {
        var inicio = Stopwatch.GetTimestamp();
        flt ??= new Filters();
        var ahora = now is { } nn and not 0 ? nn : Reloj();
        var floor = RetentionFloor(ahora);
        var hasta = to ?? ahora;
        if (hasta <= frm)
        {
            throw new ConsultaInvalidaException("'to' must be greater than 'from'");
        }
        var clamped = false;
        if (frm < floor)
        {
            frm = floor;
            clamped = true;
        }
        if (hasta <= frm)
        {
            hasta = frm + 1;
        }
        var mp = Math.Max(10, Math.Min(maxPoints is null or 0 ? 600 : maxPoints.Value, AlmacenConstantes.MaxPointsCap));
        var span = hasta - frm;
        var reqRes = res;
        long r;
        if (string.IsNullOrEmpty(res) || res == "auto")
        {
            r = ResolucionAuto(span, mp);
        }
        else
        {
            if (!long.TryParse(res.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var pedido))
            {
                throw new ConsultaInvalidaException($"invalid literal for int() with base 10: '{res}'");
            }
            if (pedido < 1)
            {
                throw new ConsultaInvalidaException("invalid res");
            }
            r = AlmacenConstantes.ResChoices.FirstOrDefault(x => x >= pedido, AlmacenConstantes.ResChoices[^1]);
            if (span / r > mp)
            {
                r = ResolucionAuto(span, mp);
            }
        }
        var usarEventos = !flt.Aggregable
            || ((r < 60 || span <= AlmacenConstantes.EventsPathMaxS) && span <= AlmacenConstantes.EventsMaxWindowS);
        int tier = 0;
        if (!usarEventos)
        {
            r = Math.Max(r, 60);
            int? elegido;
            while (true)
            {
                elegido = ElegirTier(r, frm, ahora);
                if (elegido is not null || r >= AlmacenConstantes.ResChoices[^1])
                {
                    break;
                }
                r = AlmacenConstantes.ResChoices.First(x => x > r);     // el tier pedido está purgado: subir al siguiente
            }
            if (elegido is null)
            {
                elegido = 3600;
                r = 3600;
            }
            tier = elegido.Value;
        }
        var t0 = (long)Math.Floor(frm / r) * r;
        if (since is { } sinceTs)
        {
            t0 = Math.Max(t0, (long)Math.Floor(sinceTs / r) * r);
        }
        var n = (int)Math.Max(1, Math.Ceiling((hasta - t0) / r));
        if (n > 20000)
        {
            throw new ConsultaInvalidaException("too many points; increase res");
        }
        var tEnd = t0 + n * r;
        var counts = ClavesClase.ToDictionary(c => c, _ => new long[n], StringComparer.Ordinal);
        var p95 = new double?[n];
        var media = new double?[n];
        var p05 = new double?[n];
        var truncated = false;
        double? scannedFrom = null;
        var p95Ok = true;
        var source = usarEventos ? "events" : "agg" + tier;
        using (var l = PrestarLector(PresupuestoSeries))
        {
            var db = l.Conn;
            if (usarEventos)
            {
                var (w, a) = flt.EventsWhere();
                object loEff = t0;
                if (flt.Q is not null)
                {
                    var rOff = Filas(db, "SELECT ts FROM events WHERE ts>=? AND ts<? ORDER BY ts DESC LIMIT 1 OFFSET ?",
                        t0, tEnd, (long)MaxScanRows);
                    if (rOff.Count > 0 && rOff[0][0] is double tsOff)
                    {
                        loEff = tsOff;
                        truncated = true;
                        scannedFrom = tsOff;
                    }
                }
                var idx = flt.Trace is not null ? " INDEXED BY idx_trace" : flt.Sess is not null ? " INDEXED BY idx_sess" : "";
                var where = string.Join(" AND ", new[] { "ts>=?", "ts<?" }.Concat(w));
                var args = new List<object?> { r, loEff, tEnd };
                args.AddRange(a);
                var i0 = t0 / r;
                Leer(db, $"SELECT CAST(ts/? AS INTEGER) b, cls, COUNT(*) FROM events{idx} WHERE {where} GROUP BY b, cls", args,
                    rd =>
                    {
                        var i = rd.GetInt64(0) - i0;
                        if (i >= 0 && i < n)
                        {
                            counts[rd.GetInt64(1).ToString(CultureInfo.InvariantCulture)][i] += rd.GetInt64(2);
                        }
                    });
                // p95 exacto (solo http con dur)
                if (flt.Kinds is null || flt.Kinds.Contains("http"))
                {
                    var durs = new Dictionary<long, List<double>>();
                    Leer(db, $"SELECT CAST(ts/? AS INTEGER) b, dur FROM events{idx} WHERE {where} AND kind='http' AND dur IS NOT NULL", args,
                        rd =>
                        {
                            var i = rd.GetInt64(0) - i0;
                            if (i >= 0 && i < n)
                            {
                                if (!durs.TryGetValue(i, out var lista))
                                {
                                    durs[i] = lista = [];
                                }
                                lista.Add(rd.GetDouble(1));
                            }
                        });
                    foreach (var (i, lista) in durs)
                    {
                        p95[i] = Redondear2(UtilAlmacen.P95Exacto(lista));
                        if (latencia)
                        {
                            media[i] = Redondear2(UtilAlmacen.MediaExacta(lista));
                            p05[i] = Redondear2(UtilAlmacen.P95Exacto(lista, 0.05));
                        }
                    }
                }
            }
            else
            {
                var (w, a) = flt.AggWhere();
                var bLo = t0 / tier;
                var bHi = (long)Math.Ceiling((double)tEnd / tier);
                var args = new List<object?> { bLo, bHi };
                args.AddRange(a);
                var extra = w.Count > 0 ? "AND " + string.Join(" AND ", w) : "";
                Leer(db, $"SELECT b, cls, SUM(n) FROM agg_n{tier} WHERE b>=? AND b<? {extra} GROUP BY b, cls", args,
                    rd =>
                    {
                        var i = DivEntera(rd.GetInt64(0) * tier - t0, r);
                        if (i >= 0 && i < n)
                        {
                            counts[rd.GetInt64(1).ToString(CultureInfo.InvariantCulture)][i] += rd.GetInt64(2);
                        }
                    });
                if (flt.Kinds is not null && !flt.Kinds.Contains("http"))
                {
                    p95Ok = false;     // agg_h no distingue kind
                }
                else
                {
                    var (hw, ha) = flt.AggWhere(conKind: false);
                    var hargs = new List<object?> { bLo, bHi };
                    hargs.AddRange(ha);
                    var hextra = hw.Count > 0 ? "AND " + string.Join(" AND ", hw) : "";
                    var hists = new Dictionary<long, Dictionary<int, long>>();
                    Leer(db, $"SELECT b, bin, SUM(n) FROM agg_h{tier} WHERE b>=? AND b<? {hextra} GROUP BY b, bin", hargs,
                        rd =>
                        {
                            var i = DivEntera(rd.GetInt64(0) * tier - t0, r);
                            var c = rd.GetInt64(2);
                            if (i >= 0 && i < n && c > 0)
                            {
                                if (!hists.TryGetValue(i, out var h))
                                {
                                    hists[i] = h = [];
                                }
                                var bin = (int)rd.GetInt64(1);
                                h[bin] = (h.TryGetValue(bin, out var previo) ? previo : 0) + c;
                            }
                        });
                    foreach (var (i, h) in hists)
                    {
                        p95[i] = Redondear2(UtilAlmacen.P95DesdeHistograma(h));
                        if (latencia)
                        {
                            media[i] = Redondear2(UtilAlmacen.MediaDesdeHistograma(h));
                            p05[i] = Redondear2(UtilAlmacen.P95DesdeHistograma(h, 0.05));
                        }
                    }
                }
            }
        }
        // sin negativos (resta de reenvíos que cambian de clase en el límite del rango)
        foreach (var c in counts.Values)
        {
            for (var i = 0; i < c.Length; i++)
            {
                if (c[i] < 0)
                {
                    c[i] = 0;
                }
            }
        }
        var totals = new Dictionary<string, object?>(StringComparer.Ordinal);
        long todos = 0;
        foreach (var (k, v) in counts)
        {
            var s = v.Sum();
            totals[k] = s;
            todos += s;
        }
        totals["all"] = todos;
        var salida = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["from"] = frm,
            ["to"] = hasta,
            ["res"] = r,
            ["requested_res"] = string.IsNullOrEmpty(reqRes) ? "auto" : reqRes,
            ["n"] = (long)n,
            ["t0"] = t0,
            ["step"] = r,
            ["counts"] = counts.ToDictionary(kv => kv.Key, kv => (object?)kv.Value, StringComparer.Ordinal),
            ["p95"] = p95,
            ["totals"] = totals,
            ["source"] = source,
            ["exact"] = usarEventos && !truncated,
            ["p95_exact"] = usarEventos,
            ["p95_available"] = p95Ok,
            ["truncated"] = truncated,
            ["partial_last"] = t0 + n * r > ahora,
            ["retention_from"] = floor,
            ["live_edge"] = ahora,
            ["elapsed_ms"] = MillisDesde(inicio),
        };
        if (truncated)
        {
            salida["scanned_from"] = scannedFrom;
        }
        if (clamped)
        {
            salida["clamped_from"] = true;
        }
        if (latencia)
        {
            // Solo si se pide (?lat=1): el contrato base de /api/series no cambia.
            salida["avg"] = media;
            salida["p05"] = p05;
        }
        return salida;
    }

    // ------------------------------------------------------------------ window (tabla)

    /// <summary>Cursor «&lt;ts&gt;:&lt;id&gt;» de la paginación por keyset (<c>_parse_after</c>).</summary>
    internal static (double Ts, long Id) ParsearAfter(string after)
    {
        var corte = after.LastIndexOf(':');
        if (corte >= 0
            && TryFloatPython(after[..corte], out var ts)
            && double.IsFinite(ts) // Python acepta nan/inf y devuelve una página vacía; aquí SQLite no puede enlazarlos: 400
            && long.TryParse(after[(corte + 1)..].Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var id))
        {
            return (ts, id);
        }
        throw new ConsultaInvalidaException("invalid 'after' cursor (expected '<ts>:<id>')");
    }

    private static bool TryFloatPython(string s, out double valor)
    {
        s = s.Trim();
        var sinSigno = s.TrimStart('+', '-');
        var signo = s.StartsWith('-') ? -1.0 : 1.0;
        switch (sinSigno.ToLowerInvariant())
        {
            case "inf" or "infinity":
                valor = signo * double.PositiveInfinity;
                return s.Length - sinSigno.Length <= 1;
            case "nan":
                valor = double.NaN;
                return s.Length - sinSigno.Length <= 1;
        }
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out valor) && double.IsFinite(valor);
    }

    /// <summary>
    /// Una página de eventos en orden temporal con paginación por keyset <c>(ts,id)</c> (<c>GET /api/events/window</c>).
    /// Lee en trozos de tiempo crecientes hasta llenar la página o agotar <paramref name="scanBudget"/> (entonces
    /// <c>partial</c> y un cursor <c>next</c> para seguir). <paramref name="direction"/> es <c>back</c> o <c>fwd</c>.
    /// </summary>
    public Dictionary<string, object?> Window(double? ts = null, string direction = "back", string? after = null, int? limit = 50,
        double? fromTs = null, double? toTs = null, Filters? flt = null, double scanBudget = 0.4, bool? wantTotal = null,
        string cols = "full", double? now = null)
    {
        flt ??= new Filters();
        var ahora = now is { } nn and not 0 ? nn : Reloj();
        var floor = RetentionFloor(ahora);
        var lim = Math.Max(1, Math.Min(limit is null or 0 ? 50 : limit.Value, 700));
        var back = direction != "fwd";
        var cTs = ts ?? ahora;
        double curTs;
        long curId;
        if (!string.IsNullOrEmpty(after))
        {
            (curTs, curId) = ParsearAfter(after);
        }
        else
        {
            (curTs, curId) = back ? (cTs, AlmacenConstantes.BigId) : (cTs, -1L);
        }
        double lo, hi;
        if (back)
        {
            lo = Math.Max(fromTs ?? cTs - 86400, floor);
            hi = curTs;
        }
        else
        {
            hi = toTs ?? cTs + 86400;
            lo = Math.Max(curTs, floor);
        }
        var (w, a) = flt.EventsWhere();
        var idx = flt.Trace is not null ? " INDEXED BY idx_trace" : flt.Sess is not null ? " INDEXED BY idx_sess" : "";
        var countIdx = idx;
        var t0 = Stopwatch.GetTimestamp();
        var rows = new List<object?[]>();
        var partial = false;
        double? scannedTo = null;
        double span = 30.0;
        var need = lim + 1;
        var extraW = w.Count > 0 ? "AND " + string.Join(" AND ", w) : "";
        bool hasMore;
        string? nxt = null;
        long? total = null;
        var totalExact = false;
        using (var l = PrestarLector())
        {
            var db = l.Conn;
            if (flt.Sess is not null)
            {
                // sesión frecuente (muchas filas): recorrer por ts (idx_cov) y parar al llenar la página es mucho más
                // barato que ordenar miles de filas del índice de sesión; sesión rara: usar idx_sess.
                var nS = (long)Filas(db, "SELECT COUNT(*) FROM (SELECT 1 FROM events INDEXED BY idx_sess WHERE sess=? LIMIT 5001)", flt.Sess)[0][0]!;
                if (nS > 5000)
                {
                    idx = " INDEXED BY idx_cov";
                }
            }
            if (back)
            {
                var scanHiTs = curTs;
                var scanHiId = curId;
                while (rows.Count < need)
                {
                    if (scanHiTs < lo)
                    {
                        break;
                    }
                    var remaining = scanBudget - Segundos(t0);
                    if (remaining <= 0 && scannedTo is not null)
                    {
                        partial = true;
                        break;
                    }
                    remaining = Math.Max(remaining, 0.05);        // al menos un trozo: garantiza progreso del cursor
                    var segLo = Math.Max(lo, scanHiTs - span);
                    var sql = $"SELECT {SelEvento} FROM events{idx} WHERE ts>=? AND ts<=? AND (ts,id)<(?,?) {extraW} ORDER BY ts DESC, id DESC LIMIT ?";
                    var args = new List<object?> { segLo, scanHiTs, scanHiTs, scanHiId };
                    args.AddRange(a);
                    args.Add((long)(need - rows.Count));
                    var seg = EjecutarConPresupuesto(db, sql, args, remaining);
                    if (seg is null)
                    {
                        partial = true;
                        break;
                    }
                    rows.AddRange(seg);
                    if (rows.Count >= need)
                    {
                        break;
                    }
                    scanHiTs = segLo;
                    scanHiId = -1;
                    scannedTo = segLo;
                    if (segLo <= lo)
                    {
                        break;
                    }
                    span *= 2;
                }
            }
            else
            {
                var scanLoTs = curTs;
                var scanLoId = curId;
                while (rows.Count < need)
                {
                    if (scanLoTs > hi)
                    {
                        break;
                    }
                    var remaining = scanBudget - Segundos(t0);
                    if (remaining <= 0 && scannedTo is not null)
                    {
                        partial = true;
                        break;
                    }
                    remaining = Math.Max(remaining, 0.05);
                    var segHi = Math.Min(hi, scanLoTs + span);
                    var sql = $"SELECT {SelEvento} FROM events{idx} WHERE ts>=? AND ts<=? AND (ts,id)>(?,?) {extraW} ORDER BY ts ASC, id ASC LIMIT ?";
                    var args = new List<object?> { scanLoTs, segHi, scanLoTs, scanLoId };
                    args.AddRange(a);
                    args.Add((long)(need - rows.Count));
                    var seg = EjecutarConPresupuesto(db, sql, args, remaining);
                    if (seg is null)
                    {
                        partial = true;
                        break;
                    }
                    rows.AddRange(seg);
                    if (rows.Count >= need)
                    {
                        break;
                    }
                    scanLoTs = segHi;
                    scanLoId = AlmacenConstantes.BigId;
                    scannedTo = segHi;
                    if (segHi >= hi)
                    {
                        break;
                    }
                    span *= 2;
                }
            }
            hasMore = false;
            if (rows.Count > lim)
            {
                rows = rows.GetRange(0, lim);
                hasMore = true;
                nxt = Cursor(rows[^1]);
            }
            else if (partial)
            {
                hasMore = true;
                if (rows.Count > 0)
                {
                    nxt = Cursor(rows[^1]);
                    scannedTo ??= (double)rows[^1][2]!;
                }
                else if (scannedTo is { } sc)
                {
                    nxt = $"{JsonPython.ReprFloat(sc)}:{(back ? -1L : AlmacenConstantes.BigId)}";
                }
            }
            var quiereTotal = wantTotal ?? string.IsNullOrEmpty(after);
            if (quiereTotal)
            {
                var tw = string.Join(" AND ", new[] { "ts>=?", "ts<=?" }.Concat(w));
                var (loC, hiC) = back ? (lo, cTs) : (Math.Max(cTs, floor), hi);
                var targs = new List<object?> { loC, hiC };
                targs.AddRange(a);
                var rc = EjecutarConPresupuesto(db, $"SELECT COUNT(*) FROM events{countIdx} WHERE {tw}", targs, scanBudget);
                if (rc is not null)
                {
                    total = Convert.ToInt64(rc[0][0], CultureInfo.InvariantCulture);
                    totalExact = true;
                }
            }
        }
        string[] esquema;
        List<List<object?>> items;
        if (cols == "min")
        {
            esquema = EsquemaMin;
            items = rows.Select(r =>
            {
                var d = ResumenDict(r);
                return EsquemaMin.Select(k => d.GetValueOrDefault(k)).ToList();
            }).ToList();
        }
        else
        {
            esquema = [.. SummaryKeys.Todas];
            items = rows.Select(r => ResumenFila(r)).ToList();
        }
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["schema"] = esquema,
            ["items"] = items,
            ["next"] = nxt,
            ["has_more"] = hasMore,
            ["total"] = total,
            ["total_exact"] = totalExact,
            ["partial"] = partial,
            ["scanned_to"] = partial ? scannedTo : null,
            ["at"] = cTs,
            ["dir"] = back ? "back" : "fwd",
            ["retention_from"] = floor,
            ["elapsed_ms"] = MillisDesde(t0),
        };
    }

    /// <summary>El cursor de la fila: <c>"%r:%d" % (ts, id)</c>.</summary>
    private static string Cursor(object?[] fila) =>
        $"{JsonPython.ReprFloat(Convert.ToDouble(fila[2], CultureInfo.InvariantCulture))}:{Convert.ToInt64(fila[0], CultureInfo.InvariantCulture)}";

    /// <summary>Ejecuta la consulta con un plazo; <c>null</c> si SQLite la interrumpe por agotarlo (<c>_run_budget</c>).</summary>
    private static List<object?[]>? EjecutarConPresupuesto(SqliteConnection db, string sql, IReadOnlyList<object?> args, double presupuesto)
    {
        var fin = Stopwatch.GetTimestamp() + (long)(Math.Max(0.01, presupuesto) * Stopwatch.Frequency);
        raw.sqlite3_progress_handler(db.Handle, ProgresoCadaInstruccionesVentana, _ => Stopwatch.GetTimestamp() > fin ? 1 : 0, null);
        try
        {
            return Filas(db, sql, args.ToArray());
        }
        catch (SqliteException e) when (e.SqliteErrorCode == SqliteInterrupt)
        {
            return null;
        }
        finally
        {
            raw.sqlite3_progress_handler(db.Handle, 0, null, null);
        }
    }

    // ------------------------------------------------------------------ utilidades

    /// <summary>Recorre las filas de una consulta sin materializarlas (para los bucles de la serie).</summary>
    private static void Leer(SqliteConnection db, string sql, IReadOnlyList<object?> args, Action<SqliteDataReader> porFila)
    {
        using var cmd = Comando(db, sql, args.ToArray());
        using var rd = cmd.ExecuteReader();
        while (rd.Read())
        {
            porFila(rd);
        }
    }

    /// <summary><c>a // b</c> de Python con enteros (redondea hacia menos infinito).</summary>
    private static long DivEntera(long a, long b)
    {
        var q = a / b;
        return (a % b != 0 && (a < 0) != (b < 0)) ? q - 1 : q;
    }

    private static double Segundos(long desde) => (Stopwatch.GetTimestamp() - desde) / (double)Stopwatch.Frequency;

    private static long MillisDesde(long desde) => (long)Math.Round(Segundos(desde) * 1000, MidpointRounding.ToEven);

    /// <summary><c>round(v, 2)</c> de Python (ver <see cref="RedondeoPython"/>); <c>null</c> se queda en <c>null</c>.</summary>
    private static double? Redondear2(double? v) => v is { } x ? RedondeoPython.Redondear(x, 2) : null;
}
