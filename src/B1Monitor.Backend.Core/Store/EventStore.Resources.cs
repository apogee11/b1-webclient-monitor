using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using B1Monitor.Contracts;

namespace B1Monitor.Backend.Core.Store;

/// <summary>
/// Muestras de recursos (<c>res_samples</c>): tier 0 = una cada 10 s hasta 24 h; tier 1 = una por minuto (media y máximos)
/// hasta la retención. Igual que <c>put_res</c>/<c>resources_at</c>/<c>resources_range</c>/<c>resources_chart</c> de
/// <c>eventstore.py</c>. Los resultados son diccionarios con el mismo orden de claves que el <c>dict</c> de Python.
/// </summary>
public sealed partial class EventStore
{
    private static readonly HashSet<string> ClavesEnteras = new(StringComparer.Ordinal)
    {
        "mem_used", "mem_total", "ncpu", "ws", "priv", "thr", "hnd", "conn", "n", "up", "ior", "iow", "rx", "tx",
    };

    private readonly Dictionary<string, double> _resLast = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double> _resAccT = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (long Minuto, AcumuladorRecursos Acc)> _resMin = new(StringComparer.Ordinal);

    /// <summary>Suma y máximo (con su tipo original, para serializar <c>20</c> frente a <c>20.0</c> como Python) de un campo.</summary>
    private sealed class ParAcum
    {
        public double Total;
        public object Max = 0L;
        public double MaxD;
    }

    private sealed class AcumuladorRecursos
    {
        public int N;
        public readonly Dictionary<string, ParAcum> Sys = new(StringComparer.Ordinal);
        public readonly Dictionary<string, Dictionary<string, ParAcum>> Svc = new(StringComparer.Ordinal);
    }

    /// <summary>Número JSON (no booleano): <c>long</c>, <c>double</c> y demás tipos numéricos de .NET.</summary>
    private static bool EsNumero(object? v, out double d, out object normalizado)
    {
        switch (v)
        {
            case long l: d = l; normalizado = l; return true;
            case int i: d = i; normalizado = (long)i; return true;
            case short s: d = s; normalizado = (long)s; return true;
            case byte b: d = b; normalizado = (long)b; return true;
            case double x: d = x; normalizado = x; return true;
            case float f: d = f; normalizado = (double)f; return true;
            case decimal m: d = (double)m; normalizado = d; return true;
            default: d = 0; normalizado = 0L; return false;
        }
    }

    /// <summary>Verdad de Python para un valor JSON.</summary>
    private static bool Verdadero(object? v) => v switch
    {
        null => false,
        bool b => b,
        string s => s.Length > 0,
        long l => l != 0,
        double d => d != 0,
        System.Collections.ICollection c => c.Count > 0,
        _ => true,
    };

    private static object? Obtener(IDictionary<string, object?>? d, string clave) =>
        d is not null && d.TryGetValue(clave, out var v) ? v : null;

    private static object? Normalizar(object? v) => v is JsonElement e ? ValorJson.Convertir(e) : v;

    /// <summary><c>json.dumps(obj, separators=(",", ":"))</c> de Python: ASCII escapado (<c>ensure_ascii=True</c>).</summary>
    internal static string JsonAscii(object? valor)
    {
        var json = JsonPython.Codificar(valor);
        StringBuilder? sb = null;
        for (var i = 0; i < json.Length; i++)
        {
            var c = json[i];
            if (c > '~')
            {
                sb ??= new StringBuilder(json.Length + 16).Append(json, 0, i);
                sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
            }
            else
            {
                sb?.Append(c);
            }
        }
        return sb?.ToString() ?? json;
    }

    /// <summary>La muestra sin el campo <c>pids</c> de cada servicio (se guarda solo lo que hace falta para las gráficas).</summary>
    private static Dictionary<string, object?> RecortarMuestra(IDictionary<string, object?> s)
    {
        var copia = new Dictionary<string, object?>(s, StringComparer.Ordinal);
        var svc = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (Normalizar(Obtener(s, "svc")) is IDictionary<string, object?> origen)
        {
            foreach (var (k, v0) in origen)
            {
                var v = Normalizar(v0);
                if (v is IDictionary<string, object?> d)
                {
                    var sin = new Dictionary<string, object?>(StringComparer.Ordinal);
                    foreach (var (kk, vv) in d)
                    {
                        if (kk != "pids")
                        {
                            sin[kk] = vv;
                        }
                    }
                    v = sin;
                }
                svc[k] = v;
            }
        }
        copia["svc"] = svc;
        return copia;
    }

    private static void Sumar(Dictionary<string, ParAcum> almacen, string clave, double d, object valor)
    {
        if (!almacen.TryGetValue(clave, out var e))
        {
            almacen[clave] = new ParAcum { Total = d, Max = valor, MaxD = d };
            return;
        }
        e.Total += d;
        if (d > e.MaxD)
        {
            e.MaxD = d;
            e.Max = valor;
        }
    }

    private static void Acumular(AcumuladorRecursos acc, IDictionary<string, object?> s)
    {
        acc.N++;
        if (Normalizar(Obtener(s, "sys")) is IDictionary<string, object?> sys)
        {
            foreach (var (k, v) in sys)
            {
                if (EsNumero(Normalizar(v), out var d, out var n))
                {
                    Sumar(acc.Sys, k, d, n);
                }
            }
        }
        if (Normalizar(Obtener(s, "svc")) is IDictionary<string, object?> svc)
        {
            foreach (var (nombre, v0) in svc)
            {
                if (Normalizar(v0) is IDictionary<string, object?> d)
                {
                    if (!acc.Svc.TryGetValue(nombre, out var a))
                    {
                        a = acc.Svc[nombre] = new Dictionary<string, ParAcum>(StringComparer.Ordinal);
                    }
                    foreach (var (k, v) in d)
                    {
                        if (EsNumero(Normalizar(v), out var x, out var n))
                        {
                            Sumar(a, k, x, n);
                        }
                    }
                }
            }
        }
    }

    private static object Promedio(string clave, ParAcum p, int n) =>
        ClavesEnteras.Contains(clave) ? (object)(long)(p.Total / n) : RedondeoPython.Redondear(p.Total / n, 2);

    /// <summary>Escribe la fila del minuto (tier 1) con la media y los máximos acumulados. Con <see cref="WLock"/> tomado.</summary>
    private void VolcarMinuto(string detector, long minuto, AcumuladorRecursos acc)
    {
        var n = Math.Max(1, acc.N);
        var sys = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (k, p) in acc.Sys)
        {
            sys[k] = Promedio(k, p, n);
            if (k is "cpu" or "mem_used")
            {
                sys[k + "_max"] = p.Max;
            }
        }
        var svc = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (nombre, a) in acc.Svc)
        {
            var d = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var (k, p) in a)
            {
                d[k] = Promedio(k, p, n);
                if (k is "cpu" or "ws")
                {
                    d[k + "_max"] = p.Max;
                }
            }
            svc[nombre] = d;
        }
        var muestra = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["t"] = minuto * 60 + 30.0, ["tier"] = 1L, ["sys"] = sys, ["svc"] = svc,
        };
        Ejecutar(Db, "INSERT OR REPLACE INTO res_samples(tier,detector,ts,data) VALUES(1,?,?,?)",
            detector, (double)(minuto * 60), JsonAscii(muestra));
    }

    /// <summary>
    /// Persiste una muestra de recursos (idempotente por (detector, ts)): tier 0 si pasaron ≥ 9,5 s desde la última (o el
    /// reloj retrocede) y acumula para el tier 1 del minuto. Devuelve <c>true</c> si la fila del tier 0 era nueva.
    /// </summary>
    public bool PutRes(string? detector, IDictionary<string, object?> sample)
    {
        if (!EsNumero(Normalizar(Obtener(sample, "t")), out var t, out _))
        {
            return false;
        }
        detector = string.IsNullOrEmpty(detector) ? "?" : detector;
        lock (WLock)
        {
            var nueva = false;
            var ultima = _resLast.GetValueOrDefault(detector, 0);
            if (t - ultima >= AlmacenConstantes.Res0Step - 0.5 || t < ultima)
            {
                var n = Ejecutar(Db, "INSERT OR IGNORE INTO res_samples(tier,detector,ts,data) VALUES(0,?,?,?)",
                    detector, t, JsonAscii(RecortarMuestra(sample)));
                if (n > 0)
                {
                    nueva = true;
                    _resLast[detector] = t;
                }
            }
            if (t <= _resAccT.GetValueOrDefault(detector, 0))
            {
                return nueva;
            }
            _resAccT[detector] = t;
            var minuto = UtilAlmacen.CuboDe(t, 60);
            AcumuladorRecursos? acc = null;
            if (_resMin.TryGetValue(detector, out var actual))
            {
                if (actual.Minuto != minuto)
                {
                    VolcarMinuto(detector, actual.Minuto, actual.Acc);
                }
                else
                {
                    acc = actual.Acc;
                }
            }
            acc ??= new AcumuladorRecursos();
            Acumular(acc, sample);
            _resMin[detector] = (minuto, acc);
            return nueva;
        }
    }

    /// <summary>Muestra dada como JSON (p. ej. un <see cref="JsonElement"/> de objeto).</summary>
    public bool PutRes(string? detector, JsonElement sample) =>
        ValorJson.Convertir(sample) is IDictionary<string, object?> d && PutRes(detector, d);

    /// <summary>Escribe los minutos en curso (se llama al cerrar; los minutos vuelven a escribirse con REPLACE).</summary>
    public void FlushRes()
    {
        lock (WLock)
        {
            foreach (var (det, (minuto, acc)) in _resMin.ToList())
            {
                if (acc.N > 0)
                {
                    VolcarMinuto(det, minuto, acc);
                }
            }
        }
    }

    private static List<string> DetectoresRes(SqliteConnection db, long tier)
    {
        var salida = new List<string>();
        var ultimo = "";
        while (true)
        {
            var f = Filas(db, "SELECT detector FROM res_samples WHERE tier=? AND detector>? ORDER BY detector LIMIT 1",
                tier, ultimo);
            if (f.Count == 0)
            {
                return salida;
            }
            ultimo = (string)f[0][0]!;
            salida.Add(ultimo);
        }
    }

    private static object? ParsearMuestra(object? data)
    {
        using var doc = JsonDocument.Parse((string)data!);
        return ValorJson.Convertir(doc.RootElement);
    }

    /// <summary>La muestra de recursos más cercana (≤ <paramref name="ts"/>) o un hueco; ver <c>resources_at</c>.</summary>
    public Dictionary<string, object?> ResourcesAt(double ts, string? detector = null, double? now = null)
    {
        var ahora = now is { } n && n != 0 ? n : Reloj();
        var suelo = RetentionFloor(ahora);
        var vacio = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["ts"] = ts, ["sample_ts"] = null, ["age_s"] = null, ["tier"] = null, ["gap"] = true, ["detector"] = detector,
            ["sample"] = null,
        };
        if (ts < suelo)
        {
            return vacio;
        }
        var cands = new Dictionary<long, object?[]?>();
        using (var l = PrestarLector())
        {
            for (long tier = 0; tier <= 1; tier++)
            {
                var dets = detector is { Length: > 0 } ? new List<string> { detector } : DetectoresRes(l.Conn, tier);
                object?[]? mejor = null;
                foreach (var d in dets)
                {
                    var f = Filas(l.Conn, "SELECT detector,ts,data FROM res_samples WHERE tier=? AND detector=? AND ts<=? " +
                                          "ORDER BY ts DESC LIMIT 1", tier, d, ts);
                    if (f.Count > 0 && (mejor is null || (double)f[0][1]! > (double)mejor[1]!))
                    {
                        mejor = f[0];
                    }
                }
                cands[tier] = mejor;
            }
        }
        foreach (var (tier, paso) in new[] { (0L, AlmacenConstantes.Res0Step), (1L, (double)AlmacenConstantes.Res1Step) })
        {
            var fila = cands[tier];
            if (fila is null)
            {
                continue;
            }
            var edad = ts - (double)fila[1]!;
            if (edad <= Math.Max(15.0, 2 * paso))
            {
                return new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["ts"] = ts, ["sample_ts"] = fila[1], ["age_s"] = RedondeoPython.Redondear(edad, 1),
                    ["tier"] = tier == 0 ? "raw" : "min", ["gap"] = false, ["detector"] = fila[0],
                    ["sample"] = ParsearMuestra(fila[2]),
                };
            }
        }
        var fila0 = cands[0] ?? cands[1];
        if (fila0 is not null)
        {
            vacio["sample_ts"] = fila0[1];
            vacio["age_s"] = RedondeoPython.Redondear(ts - (double)fila0[1]!, 1);
            vacio["detector"] = fila0[0];
        }
        return vacio;
    }

    /// <summary>
    /// Muestras de un rango para las tarjetas de Recursos (un solo servidor: el pedido o, sin <paramref name="detector"/>,
    /// el primero por orden alfabético), diezmadas a unas <paramref name="maxPoints"/>; ver <c>resources_range</c>.
    /// </summary>
    public Dictionary<string, object?> ResourcesRange(double frm, double to, int maxPoints = 150, string? detector = null,
        double? now = null)
    {
        var ahora = now is { } n && n != 0 ? n : Reloj();
        frm = Math.Max(frm, RetentionFloor(ahora));
        maxPoints = Math.Max(10, Math.Min(maxPoints != 0 ? maxPoints : 150, 1000));
        long tier = frm >= ahora - AlmacenConstantes.Res0KeepS ? 0 : 1;
        var muestras = new List<object?>();
        string? det;
        double paso;
        int stride;
        using (var l = PrestarLector())
        {
            (List<double> Tss, string? Det) Lista(long tr)
            {
                string? d0 = detector;
                if (detector is not { Length: > 0 })
                {
                    var dets = DetectoresRes(l.Conn, tr);
                    if (dets.Count == 0)
                    {
                        return (new List<double>(), null);
                    }
                    d0 = dets[0];
                }
                return (Filas(l.Conn, "SELECT ts FROM res_samples WHERE tier=? AND detector=? AND ts>=? AND ts<=? ORDER BY ts",
                    tr, d0, frm, to).Select(r => (double)r[0]!).ToList(), d0);
            }
            var (tss, d) = Lista(tier);
            if (tss.Count == 0 && tier == 0)
            {
                tier = 1;
                (tss, d) = Lista(1);
            }
            det = d;
            paso = tier == 0 ? AlmacenConstantes.Res0Step : AlmacenConstantes.Res1Step;
            stride = Math.Max(1, (int)Math.Ceiling(tss.Count / (double)maxPoints));
            var elegidos = tss.Where((_, i) => i % stride == 0).ToList();
            for (var i = 0; i < elegidos.Count; i += 400)
            {
                var trozo = elegidos.Skip(i).Take(400).ToList();
                var args = new List<object?> { tier, det };
                args.AddRange(trozo.Cast<object?>());
                foreach (var f in Filas(l.Conn, "SELECT data FROM res_samples WHERE tier=? AND detector=? AND ts IN (" +
                                                string.Join(",", trozo.Select(_ => "?")) + ") ORDER BY ts", args.ToArray()))
                {
                    muestras.Add(ParsearMuestra(f[0]));
                }
            }
        }
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["samples"] = muestras, ["res"] = tier == 0 ? paso * stride : (object)(long)(paso * stride),
            ["tier"] = tier == 0 ? "raw" : "min", ["detector"] = det, ["from"] = frm, ["to"] = to,
        };
    }

    /// <summary>
    /// Series de recursos por servidor para la gráfica de Recursos: una entrada por detector con columnas
    /// (<c>t</c> + por servicio cpu/cpu_core/priv). Sin <paramref name="detector"/> devuelve todos; ver <c>resources_chart</c>.
    /// </summary>
    public Dictionary<string, object?> ResourcesChart(double frm, double to, int maxPoints = 300, string? detector = null,
        double? now = null)
    {
        var ahora = now is { } n && n != 0 ? n : Reloj();
        frm = Math.Max(frm, RetentionFloor(ahora));
        maxPoints = Math.Max(10, Math.Min(maxPoints != 0 ? maxPoints : 300, 1500));
        long tier = frm >= ahora - AlmacenConstantes.Res0KeepS ? 0 : 1;
        var salida = new List<object?>();
        double paso;
        int stride;
        using (var l = PrestarLector())
        {
            SortedDictionary<string, List<object?[]>> Cargar(long tr)
            {
                var dets = detector is { Length: > 0 } ? new List<string> { detector } : DetectoresRes(l.Conn, tr);
                var filas = new SortedDictionary<string, List<object?[]>>(StringComparer.Ordinal);
                foreach (var d in dets)
                {
                    var q = Filas(l.Conn, "SELECT ts,data FROM res_samples WHERE tier=? AND detector=? AND ts>=? AND ts<=? " +
                                          "ORDER BY ts", tr, d, frm, to);
                    if (q.Count > 0)
                    {
                        filas[d] = q;
                    }
                }
                return filas;
            }
            var rows = Cargar(tier);
            if (rows.Count == 0 && tier == 0)
            {
                tier = 1;
                rows = Cargar(1);
            }
            paso = tier == 0 ? AlmacenConstantes.Res0Step : AlmacenConstantes.Res1Step;
            var masLarga = rows.Values.Select(v => v.Count).DefaultIfEmpty(0).Max();
            stride = Math.Max(1, (int)Math.Ceiling(masLarga / (double)maxPoints));
            foreach (var (nombre, todas) in rows)
            {
                var elegidas = todas.Where((_, i) => i % stride == 0).ToList();
                var t = new List<object?>();
                var svc = new Dictionary<string, Dictionary<string, List<object?>>>(StringComparer.Ordinal);
                object? mtot = null;
                for (var i = 0; i < elegidas.Count; i++)
                {
                    var s = ParsearMuestra(elegidas[i][1]) as IDictionary<string, object?>;
                    t.Add(elegidas[i][0]);
                    var sys = Obtener(s, "sys") as IDictionary<string, object?>;
                    var mt = Obtener(sys, "mem_total");
                    mtot = Verdadero(mt) ? mt : mtot;
                    if (Obtener(s, "svc") is IDictionary<string, object?> servicios)
                    {
                        foreach (var (sn, v) in servicios)
                        {
                            if (v is not IDictionary<string, object?> dv)
                            {
                                continue;
                            }
                            if (!svc.TryGetValue(sn, out var c))
                            {
                                c = svc[sn] = new Dictionary<string, List<object?>>(StringComparer.Ordinal)
                                {
                                    ["cpu"] = Enumerable.Repeat<object?>(null, i).ToList(),
                                    ["cpu_core"] = Enumerable.Repeat<object?>(null, i).ToList(),
                                    ["priv"] = Enumerable.Repeat<object?>(null, i).ToList(),
                                };
                            }
                            c["cpu"].Add(Obtener(dv, "cpu"));
                            c["cpu_core"].Add(Obtener(dv, "cpu_core"));
                            c["priv"].Add(Obtener(dv, "priv"));
                        }
                    }
                    foreach (var c in svc.Values)           // servicio que no estaba en esta muestra -> hueco
                    {
                        foreach (var col in c.Values)
                        {
                            if (col.Count < i + 1)
                            {
                                col.Add(null);
                            }
                        }
                    }
                }
                salida.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["name"] = nombre, ["t"] = t,
                    ["svc"] = svc.ToDictionary(kv => kv.Key, kv => (object?)kv.Value.ToDictionary(c => c.Key, c => (object?)c.Value, StringComparer.Ordinal), StringComparer.Ordinal),
                    ["mem_total"] = mtot,
                });
            }
        }
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["detectors"] = salida, ["res"] = tier == 0 ? paso * stride : (object)(long)(paso * stride),
            ["tier"] = tier == 0 ? "raw" : "min", ["from"] = frm, ["to"] = to,
        };
    }
}
