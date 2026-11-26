using System.Globalization;
using System.Text.RegularExpressions;

namespace B1Monitor.Backend.Core.Store;

/// <summary>Funciones puras del almacén (<c>redact_url</c>, <c>_cls_of</c>, <c>dur_bin</c>, p95...), iguales a las de <c>eventstore.py</c>.</summary>
public static partial class UtilAlmacen
{
    // Mismas claves que el Python. `\s` de Python (str) incluye U+001C..U+001F; se añaden al conjunto para igualarlo.
    [GeneratedRegex(
        @"([?&;](?:access_token|id_token|refresh_token|token|password|passwd|pwd|secret|sessionid|session_id|sid|code|api[_-]?key|apikey|authorization|b1session)=)[^&#\s\x1c-\x1f]*",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretQs();

    /// <summary>Enmascara los parámetros sensibles de la query y recorta a <see cref="AlmacenConstantes.UrlStoreMax"/> puntos de código.</summary>
    public static string? RedactUrl(string? url)
    {
        if (url is null)
        {
            return null;
        }
        if (url.Contains('='))
        {
            url = SecretQs().Replace(url, "$1***");
        }
        return RecortarPuntosDeCodigo(url, AlmacenConstantes.UrlStoreMax);
    }

    /// <summary>Como <c>s[:max-1] + "…"</c> de Python cuando <c>len(s) &gt; max</c> (cuenta puntos de código, no unidades UTF-16).</summary>
    public static string RecortarPuntosDeCodigo(string s, int max)
    {
        if (s.Length <= max)
        {
            return s;
        }
        var puntos = 0;
        var pos = 0;
        var posCorte = 0;
        foreach (var r in s.EnumerateRunes())
        {
            if (puntos == max - 1)
            {
                posCorte = pos;
            }
            puntos++;
            pos += r.Utf16SequenceLength;
        }
        return puntos <= max ? s : string.Concat(s.AsSpan(0, posCorte), "…");
    }

    /// <summary>Clase de estado (2..5) de un evento <c>http</c>; 0 si no es http o el estado no es un número válido.</summary>
    public static int ClsOf(string? kind, object? status)
    {
        if (kind != "http")
        {
            return 0;
        }
        var s = EnteroPython(status);
        if (s is null)
        {
            return 0;
        }
        var c = FloorDiv(s.Value, 100);
        return c is >= 2 and <= 5 ? (int)c : 0;
    }

    /// <summary><c>int(x)</c> de Python para los tipos que puede traer un evento; <c>null</c> si Python lanzaría excepción.</summary>
    private static long? EnteroPython(object? v)
    {
        switch (v)
        {
            case null:
                return null;
            case bool b:
                return b ? 1 : 0;
            case int or long or short or byte:
                return Convert.ToInt64(v, CultureInfo.InvariantCulture);
            case double d:
                return double.IsFinite(d) && Math.Abs(d) < 9e18 ? (long)Math.Truncate(d) : null;
            case string s:
                return long.TryParse(s.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l) ? l : null;
            default:
                return null;
        }
    }

    private static long FloorDiv(long a, long b)
    {
        var q = a / b;
        return (a % b != 0 && (a < 0) != (b < 0)) ? q - 1 : q;
    }

    /// <summary>4 bins por octava desde 0,5 ms, acotado a [0, 63].</summary>
    public static int DurBin(double dur)
    {
        var b = Math.Truncate(Math.Log2(Math.Max(dur, AlmacenConstantes.BinBaseMs) / AlmacenConstantes.BinBaseMs) * 4);
        if (!(b >= 0))
        {
            return 0;
        }
        return b >= AlmacenConstantes.NBins ? AlmacenConstantes.NBins - 1 : (int)b;
    }

    /// <summary>p95 de un histograma {bin: n}: recorre el acumulado e interpola geométricamente dentro del bin.</summary>
    public static double? P95DesdeHistograma(IReadOnlyDictionary<int, long> hist, double q = 0.95)
    {
        long total = 0;
        foreach (var n in hist.Values)
        {
            total += n;
        }
        if (total <= 0)
        {
            return null;
        }
        var target = q * total;
        long acc = 0;
        var claves = hist.Keys.OrderBy(k => k).ToList();
        foreach (var b in claves)
        {
            var n = hist[b];
            if (acc + n >= target)
            {
                var lo = AlmacenConstantes.BinBaseMs * Math.Pow(2, b / 4.0);
                var hi = AlmacenConstantes.BinBaseMs * Math.Pow(2, (b + 1) / 4.0);
                var frac = n != 0 ? (target - acc) / n : 1.0;
                return lo * Math.Pow(hi / lo, Math.Min(1.0, Math.Max(0.0, frac)));
            }
            acc += n;
        }
        return AlmacenConstantes.BinBaseMs * Math.Pow(2, (claves[^1] + 1) / 4.0);
    }

    /// <summary>Media aproximada de un histograma {bin: n}: cada bin cuenta con su punto medio geométrico (error ≈ ±9 %).</summary>
    public static double? MediaDesdeHistograma(IReadOnlyDictionary<int, long> hist)
    {
        long total = 0;
        double suma = 0;
        foreach (var (b, n) in hist)
        {
            total += n;
            suma += n * AlmacenConstantes.BinBaseMs * Math.Pow(2, (b + 0.5) / 4.0);
        }
        return total > 0 ? suma / total : null;
    }

    /// <summary>Media exacta de una lista de duraciones.</summary>
    public static double? MediaExacta(IReadOnlyCollection<double> durs) => durs.Count == 0 ? null : durs.Average();

    /// <summary>p95 exacto (percentil «por arriba»: el elemento <c>ceil(q·n)</c>-ésimo) de una lista de duraciones.</summary>
    public static double? P95Exacto(IReadOnlyCollection<double> durs, double q = 0.95)
    {
        if (durs.Count == 0)
        {
            return null;
        }
        var s = durs.OrderBy(x => x).ToArray();
        return s[Math.Max(0, (int)Math.Ceiling(q * s.Length) - 1)];
    }

    /// <summary><c>ts // res</c> de Python con floats (CPython <c>float_floor_div</c>: puede diferir de <c>floor(ts/res)</c> por redondeo).</summary>
    public static long CuboDe(double ts, int res)
    {
        double wx = res;
        var mod = ts % wx;
        var div = (ts - mod) / wx;
        if (mod != 0 && (wx < 0) != (mod < 0))
        {
            div -= 1.0;
        }
        double suelo;
        if (div != 0)
        {
            suelo = Math.Floor(div);
            if (div - suelo > 0.5)
            {
                suelo += 1.0;
            }
        }
        else
        {
            suelo = 0;
        }
        return (long)suelo;
    }
}
