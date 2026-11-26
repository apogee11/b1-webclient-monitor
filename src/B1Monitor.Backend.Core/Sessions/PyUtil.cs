using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.Json;
using B1Monitor.Backend.Core.Store;
using B1Monitor.Contracts;

namespace B1Monitor.Backend.Core.Sessions;

/// <summary>Equivalentes mínimos de funciones de Python que usa <c>sessions.py</c> (truthiness, hget, floordiv...).</summary>
internal static class PyUtil
{
    /// <summary>Verdad de Python: None, False, 0, 0.0, "", [] y {} son falsos.</summary>
    public static bool Truthy(object? v) => v switch
    {
        null => false,
        bool b => b,
        string s => s.Length > 0,
        long l => l != 0,
        int i => i != 0,
        double d => d != 0,
        float f => f != 0,
        decimal m => m != 0,
        IDictionary d => d.Count > 0,
        ICollection c => c.Count > 0,
        _ => true,
    };

    /// <summary><c>a or b</c>: el primero verdadero o, si ninguno, el último.</summary>
    public static object? Or(params object?[] valores)
    {
        for (var i = 0; i < valores.Length - 1; i++)
        {
            if (Truthy(valores[i]))
            {
                return valores[i];
            }
        }
        return valores[^1];
    }

    /// <summary><c>d.get(k)</c>.</summary>
    public static object? Get(this IDictionary<string, object?> d, string k) => d.TryGetValue(k, out var v) ? v : null;

    public static bool EsNumero(object? v) => v is long or int or double or float or decimal;

    public static double Real(object? v) => v switch
    {
        double d => d,
        long l => l,
        int i => i,
        float f => f,
        decimal m => (double)m,
        bool b => b ? 1.0 : 0.0,
        _ => throw new InvalidCastException("No es un número: " + (v?.GetType().Name ?? "null")),
    };

    /// <summary><c>str(v)</c> para los tipos JSON.</summary>
    public static string Str(object v) => v switch
    {
        string s => s,
        bool b => b ? "True" : "False",
        long l => l.ToString(CultureInfo.InvariantCulture),
        int i => i.ToString(CultureInfo.InvariantCulture),
        double d => JsonPython.ReprFloat(d),
        _ => v.ToString() ?? "",
    };

    /// <summary><c>a // b</c> con floats positivos o negativos (floor exacto como CPython, no <c>floor(a/b)</c>).</summary>
    public static double FloorDiv(double a, double b)
    {
        var mod = a % b;
        var div = (a - mod) / b;
        if (mod != 0 && (b < 0) != (mod < 0))
        {
            mod += b;
            div -= 1.0;
        }
        double floordiv;
        if (div != 0)
        {
            floordiv = Math.Floor(div);
            if (div - floordiv > 0.5)
            {
                floordiv += 1.0;
            }
        }
        else
        {
            floordiv = 0.0;
        }
        return floordiv;
    }

    /// <summary><c>round(x)</c> de Python 3 (mitad al par) a entero.</summary>
    public static long Round(double x) => (long)Math.Round(x, MidpointRounding.ToEven);

    /// <summary><c>hget(hdrs, name)</c> de <c>httpparse.py</c>: valor de la primera cabecera con ese nombre (sin mayúsculas).</summary>
    public static string? HGet(object? headers, string name)
    {
        if (headers is not IEnumerable pares || headers is string)
        {
            return null;
        }
        var buscado = name.ToLowerInvariant();
        foreach (var par in pares)
        {
            if (par is string || par is not IEnumerable p)
            {
                continue;
            }
            var it = p.GetEnumerator();
            if (!it.MoveNext())
            {
                continue;
            }
            var k = it.Current;
            if (!it.MoveNext())
            {
                continue;
            }
            var v = it.Current;
            if (k is string ks && ks.ToLowerInvariant() == buscado)
            {
                return v as string;
            }
        }
        return null;
    }

    /// <summary><c>body.get("data")</c> de un <c>body_view</c> de tipo texto, interpretado como JSON; null si no aplica.</summary>
    public static object? BodyJson(object? body)
    {
        if (body is not IDictionary<string, object?> b || !b.TryGetValue("enc_kind", out var ek) || ek as string != "text")
        {
            return null;
        }
        if (!b.TryGetValue("data", out var d) || d is not string txt || txt.Length == 0)
        {
            return null;
        }
        try
        {
            using var doc = JsonDocument.Parse(txt);
            return ValorJson.Convertir(doc.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Decodificación base64 tolerante como <c>base64.urlsafe_b64decode</c> (descarta caracteres fuera del alfabeto).</summary>
    public static byte[]? Base64UrlTolerante(string s)
    {
        var sb = new StringBuilder(s.Length + 4);
        foreach (var c in s)
        {
            if (c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '+' or '/')
            {
                sb.Append(c);
            }
            else if (c == '-')
            {
                sb.Append('+');
            }
            else if (c == '_')
            {
                sb.Append('/');
            }
        }
        if (sb.Length % 4 == 1)
        {
            return null;
        }
        while (sb.Length % 4 != 0)
        {
            sb.Append('=');
        }
        try
        {
            return Convert.FromBase64String(sb.ToString());
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
