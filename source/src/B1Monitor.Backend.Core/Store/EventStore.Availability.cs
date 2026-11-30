using System.Globalization;
using System.Text.Json;
using B1Monitor.Contracts;

namespace B1Monitor.Backend.Core.Store;

public sealed partial class EventStore
{
    /// <summary>Sin snapshots durante más de esto (s) = el detector (o el backend) estuvo sin datos (escala con el intervalo de empuje).</summary>
    public double AvailGapS => SilencioMaximoS;

    private const double AvailGuardarCadaS = 10.0;

    // Estado en memoria de la disponibilidad (como _avail_* de eventstore.py). Internos para que clear_all (B7) los vacíe
    // con WLock tomado: AvailOpen = detector -> {k -> id de la fila abierta}; AvailLast = detector -> t del último
    // snapshot aplicado (null = desconocido); AvailSaved = detector -> último t persistido en meta.
    internal Dictionary<string, Dictionary<string, long>> AvailOpen { get; } = new(StringComparer.Ordinal);

    internal Dictionary<string, double?> AvailLast { get; } = new(StringComparer.Ordinal);

    internal Dictionary<string, double?> AvailSaved { get; } = new(StringComparer.Ordinal);

    /// <summary>Protege los tres diccionarios (orden de bloqueo: WLock y después este; el lector solo toma este).</summary>
    internal object AvailLock { get; } = new();

    private void AvailCargar(Microsoft.Data.Sqlite.SqliteConnection db, string detector)
    {
        // db es la conexión de escritura o la de un lector; ambas ven las mismas filas confirmadas.
        if (AvailOpen.ContainsKey(detector))
        {
            return;
        }
        var abiertos = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var r in Filas(db, "SELECT k,id FROM avail_iv WHERE detector=? AND t1 IS NULL AND state='down'", detector))
        {
            abiertos[(string)r[0]!] = (long)r[1]!;
        }
        AvailOpen[detector] = abiertos;
        var m = Filas(db, "SELECT v FROM meta WHERE k=?", "avail_last:" + detector);
        double? v = m.Count > 0 ? double.Parse((string)m[0][0]!, NumberStyles.Float, CultureInfo.InvariantCulture) : null;
        if (!AvailLast.ContainsKey(detector))
        {
            AvailLast[detector] = v;
        }
        AvailSaved[detector] = AvailLast[detector];
    }

    /// <summary>Atajo para el <see cref="AvailSnapshot"/> tipado del contrato.</summary>
    public int AvailApply(string detector, AvailSnapshot? snap) =>
        snap is null ? 0 : AvailApply(detector, JsonSerializer.SerializeToElement(snap));

    /// <summary>
    /// Aplica un snapshot <c>{t, targets:[{k,svc,label,up,since}]}</c> del detector: abre un intervalo <c>down</c> al pasar
    /// a caído y lo cierra al volver. Tras un hueco largo sin snapshots cierra los abiertos donde se perdió el hilo y anota
    /// un tramo <c>nodata</c> (no se sabe qué pasó: no se pinta como caída). Tolera datos sucios como el Python: sin
    /// <c>t</c> numérico no hace nada; ignora objetivos que no sean objeto o no lleven <c>k</c> (texto no vacío).
    /// Devuelve el número de cambios (intervalos abiertos/cerrados/anotados).
    /// </summary>
    public int AvailApply(string detector, JsonElement snap)
    {
        if (snap.ValueKind != JsonValueKind.Object || !snap.TryGetProperty("t", out var te) || !EsNumeroPython(te))
        {
            return 0;
        }
        var t = NumeroPython(te);
        var targets = new List<JsonElement>();
        if (snap.TryGetProperty("targets", out var ts) && ts.ValueKind == JsonValueKind.Array)
        {
            foreach (var x in ts.EnumerateArray())
            {
                if (x.ValueKind == JsonValueKind.Object && x.TryGetProperty("k", out var k)
                    && k.ValueKind == JsonValueKind.String && k.GetString()!.Length > 0)
                {
                    targets.Add(x);
                }
            }
        }
        var changes = 0;
        var avisos = new List<Avisos.CambioDisp>();
        lock (WLock)
        {
            var db = Db;
            lock (AvailLock)
            {
                AvailCargar(db, detector);
                var last = AvailLast.GetValueOrDefault(detector);
                if (last is { } l0 && t <= l0)
                {
                    return 0;                        // snapshot repetido (el pusher reenvía el último en cada lote)
                }
                var opened = AvailOpen[detector];
                Ejecutar(db, "BEGIN IMMEDIATE");
                try
                {
                    var cortadas = new HashSet<string>(StringComparer.Ordinal); // caídas que un hueco nodata interrumpe
                    if (last is { } l1 && t - l1 > AvailGapS)
                    {
                        cortadas.UnionWith(opened.Keys);
                        foreach (var rid in opened.Values.ToList())
                        {
                            Ejecutar(db, "UPDATE avail_iv SET t1=? WHERE id=?", l1, rid);
                        }
                        opened.Clear();
                        Ejecutar(db, "INSERT INTO avail_iv(detector,k,svc,label,state,t0,t1) VALUES(?,?,?,?,?,?,?)",
                            detector, "*", "", "Sin datos", "nodata", l1, t);
                        changes++;
                    }
                    var seen = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var x in targets)
                    {
                        var k = x.GetProperty("k").GetString()!;
                        seen.Add(k);
                        var up = x.TryGetProperty("up", out var u) ? u.ValueKind : JsonValueKind.Undefined;
                        if (up == JsonValueKind.False && !opened.ContainsKey(k))
                        {
                            var t0 = x.TryGetProperty("since", out var s) && EsNumeroPython(s) && NumeroPython(s) <= t
                                ? NumeroPython(s)
                                : t;
                            var svc = PyTextoOVacio(x, "svc") ?? "";
                            var label = PyTextoOVacio(x, "label") ?? k;
                            Ejecutar(db, "INSERT INTO avail_iv(detector,k,svc,label,state,t0,t1) VALUES(?,?,?,?,?,?,NULL)",
                                detector, k, svc, label, "down", t0);
                            opened[k] = (long)Filas(db, "SELECT last_insert_rowid()")[0][0]!;
                            Ejecutar(db, "DELETE FROM avail_aviso WHERE avail_id=?", opened[k]); // id reutilizado tras purgar
                            if (cortadas.Contains(k))
                            {
                                // Ya estaba caído antes del hueco y sigue caído: misma caída, sin aviso nuevo (ADR 0005/0007).
                                Ejecutar(db, "INSERT INTO avail_aviso(avail_id,tipo) VALUES(?,'down')", opened[k]);
                            }
                            else
                            {
                                avisos.Add(new("down", opened[k], detector, k, svc, label, t0, 0));
                            }
                            changes++;
                        }
                        else if (up == JsonValueKind.True && opened.TryGetValue(k, out var rid))
                        {
                            var fila = Filas(db, "SELECT svc,label,t0 FROM avail_iv WHERE id=?", rid)[0];
                            avisos.Add(new("up", rid, detector, k, (string)fila[0]!, (string)fila[1]!, Convert.ToDouble(fila[2], CultureInfo.InvariantCulture), t));
                            Ejecutar(db, "UPDATE avail_iv SET t1=? WHERE id=?", t, rid);
                            opened.Remove(k);
                            changes++;
                        }
                    }
                    foreach (var k in opened.Keys.Where(k => !seen.Contains(k)).ToList())    // objetivo que ya no se vigila
                    {
                        Ejecutar(db, "UPDATE avail_iv SET t1=? WHERE id=?", t, opened[k]);
                        opened.Remove(k);
                        changes++;
                    }
                    var guardado = AvailSaved.GetValueOrDefault(detector);
                    var persistir = guardado is null || t - guardado.Value >= AvailGuardarCadaS;
                    if (persistir)
                    {
                        Ejecutar(db, "INSERT OR REPLACE INTO meta(k,v) VALUES(?,?)", "avail_last:" + detector,
                            JsonPython.ReprFloat(t));
                    }
                    Ejecutar(db, "COMMIT");
                    if (persistir)
                    {
                        AvailSaved[detector] = t;
                    }
                }
                catch
                {
                    if (EnTransaccion(db))
                    {
                        Ejecutar(db, "ROLLBACK");
                    }
                    throw;
                }
                AvailLast[detector] = t;
            }
        }
        if (avisos.Count > 0)
        {
            AlCambioDisponibilidad?.Invoke(avisos); // fuera de los bloqueos; el receptor solo encola
        }
        return changes;
    }

    /// <summary>Caídas/restablecimientos reales (no <c>nodata</c>) de cada snapshot aplicado.</summary>
    public Action<IReadOnlyList<Avisos.CambioDisp>>? AlCambioDisponibilidad { get; set; }

    /// <summary>Episodio de uso alto abierto y ya avisado para (detector, metrica).</summary>
    public bool UsoAvisado(string detector, string metrica)
    {
        lock (WLock)
        {
            return Filas(Db, "SELECT 1 FROM usage_aviso WHERE detector=? AND metric=?", detector, metrica).Count > 0;
        }
    }

    public void UsoMarcar(string detector, string metrica, bool abierto)
    {
        lock (WLock)
        {
            Ejecutar(Db, abierto ? "INSERT OR IGNORE INTO usage_aviso(detector,metric) VALUES(?,?)" : "DELETE FROM usage_aviso WHERE detector=? AND metric=?", detector, metrica);
        }
    }

    /// <summary>Anota un aviso de ese intervalo; true = es la primera vez (hay que avisar).</summary>
    public bool AvisoMarcar(long id, string tipo)
    {
        lock (WLock)
        {
            Ejecutar(Db, "INSERT OR IGNORE INTO avail_aviso(avail_id,tipo) VALUES(?,?)", id, tipo);
            return (long)Filas(Db, "SELECT changes()")[0][0]! > 0;
        }
    }

    public bool AvisoHecho(long id, string tipo)
    {
        lock (WLock)
        {
            return Filas(Db, "SELECT 1 FROM avail_aviso WHERE avail_id=? AND tipo=?", id, tipo).Count > 0;
        }
    }

    /// <summary>
    /// Intervalos de caída que tocan [frm, to]; <c>t1</c> null = sigue caído. Si un detector lleva callado más de
    /// <see cref="AvailGapS"/>, sus caídas abiertas se recortan donde se perdió el hilo y se añade un <c>nodata</c> abierto.
    /// Devuelve <c>{intervals, detectors, from, to, now}</c> (este orden); <paramref name="now"/> 0/null = reloj.
    /// </summary>
    public Dictionary<string, object?> AvailRange(double frm, double to, double? now = null)
    {
        var ahora = now is { } n && n != 0 ? n : Reloj();
        frm = Math.Max(frm, RetentionFloor(ahora));
        List<object?[]> rows;
        HashSet<string> known;
        using (var lector = PrestarLector())
        {
            var db = lector.Conn;
            rows = Filas(db, "SELECT detector,k,svc,label,state,t0,t1 FROM avail_iv WHERE t0<=? AND (t1 IS NULL OR t1>=?) " +
                             "ORDER BY t0", to, frm);
            known = Filas(db, "SELECT DISTINCT detector FROM avail_iv").Select(r => (string)r[0]!).ToHashSet(StringComparer.Ordinal);
            lock (AvailLock)
            {
                foreach (var d in known)
                {
                    AvailCargar(db, d);
                }
            }
        }
        Dictionary<string, double> silent;
        string[] dets;
        lock (AvailLock)
        {
            silent = AvailLast.Where(kv => kv.Value is { } l && ahora - l > AvailGapS)
                .ToDictionary(kv => kv.Key, kv => kv.Value!.Value, StringComparer.Ordinal);
            dets = known.Union(AvailLast.Keys, StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal).ToArray();
        }
        var outList = new List<object?>();
        foreach (var r in rows)
        {
            var d = (string)r[0]!;
            var t1 = r[6];
            if (t1 is null && silent.TryGetValue(d, out var corte))
            {
                t1 = corte;
            }
            outList.Add(Intervalo(d, r[1], r[2], r[3], r[4], r[5], t1));
        }
        foreach (var (d, l) in silent)
        {
            if (l <= to)
            {
                outList.Add(Intervalo(d, "*", "", "Sin datos", "nodata", l, null));
            }
        }
        return new Dictionary<string, object?>
        {
            ["intervals"] = outList, ["detectors"] = dets.Cast<object?>().ToList(), ["from"] = frm, ["to"] = to, ["now"] = ahora,
        };
    }

    private static Dictionary<string, object?> Intervalo(string d, object? k, object? svc, object? label, object? state,
        object? t0, object? t1) => new()
    {
        ["detector"] = d, ["k"] = k, ["svc"] = svc, ["label"] = label, ["state"] = state, ["t0"] = t0, ["t1"] = t1,
    };

    // ------------------------------------------------------------------ semántica de Python sobre JSON sucio

    /// <summary><c>isinstance(v, (int, float))</c>: en Python <c>bool</c> es subclase de <c>int</c>.</summary>
    private static bool EsNumeroPython(JsonElement v) =>
        v.ValueKind is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False;

    private static double NumeroPython(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.True => 1.0,
        JsonValueKind.False => 0.0,
        _ => v.GetDouble(),
    };

    /// <summary><c>str(x.get(campo) or "")</c>; null si el valor es falso (para que el llamador use su alternativa).</summary>
    private static string? PyTextoOVacio(JsonElement x, string campo)
    {
        if (!x.TryGetProperty(campo, out var v))
        {
            return null;
        }
        switch (v.ValueKind)
        {
            case JsonValueKind.String:
                return v.GetString() is { Length: > 0 } s ? s : null;
            case JsonValueKind.Number:
                if (v.GetDouble() == 0)
                {
                    return null;
                }
                var raw = v.GetRawText();
                return raw.AsSpan().IndexOfAny('.', 'e', 'E') < 0 ? raw : JsonPython.ReprFloat(v.GetDouble());
            case JsonValueKind.True:
                return "True";
            case JsonValueKind.Array or JsonValueKind.Object:
                return v.GetRawText() is "[]" or "{}" ? null : v.GetRawText();
            default:
                return null;
        }
    }
}
