using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.Json;
using B1Monitor.Contracts;

namespace B1Monitor.Backend.Core.Store;

/// <summary>
/// Codificador JSON compacto que reproduce byte a byte el de Python (<c>json.JSONEncoder(ensure_ascii=False,
/// separators=(",", ":"))</c>): sin escapar el no-ASCII, <c>float</c> con el <c>repr</c> de Python (<c>40.0</c>, <c>1e-05</c>)
/// y <c>\u00xx</c> en minúscula. Importa porque el almacén compara el <c>data</c> guardado con el nuevo para decidir
/// «reenvío idéntico»: una BD escrita por Python y reenviada por .NET (y al revés) debe dar <c>dup</c>.
/// </summary>
public static class JsonPython
{
    public static string Codificar(object? valor)
    {
        var sb = new StringBuilder();
        Escribir(sb, valor);
        return sb.ToString();
    }

    private static void Escribir(StringBuilder sb, object? v)
    {
        switch (v)
        {
            case null:
                sb.Append("null");
                break;
            case bool b:
                sb.Append(b ? "true" : "false");
                break;
            case string s:
                EscribirTexto(sb, s);
                break;
            case int or long or short or byte or sbyte or ushort or uint or ulong:
                sb.Append(Convert.ToString(v, CultureInfo.InvariantCulture));
                break;
            case double d:
                sb.Append(ReprFloat(d));
                break;
            case float f:
                sb.Append(ReprFloat(f));
                break;
            case decimal m:
                sb.Append(ReprFloat((double)m));
                break;
            case JsonElement e:
                Escribir(sb, ValorJson.Convertir(e));
                break;
            case IDictionary<string, object?> dic:
                sb.Append('{');
                var primero = true;
                foreach (var kv in dic)
                {
                    if (!primero)
                    {
                        sb.Append(',');
                    }
                    primero = false;
                    EscribirTexto(sb, kv.Key);
                    sb.Append(':');
                    Escribir(sb, kv.Value);
                }
                sb.Append('}');
                break;
            case IEnumerable seq:
                sb.Append('[');
                var primeroSeq = true;
                foreach (var x in seq)
                {
                    if (!primeroSeq)
                    {
                        sb.Append(',');
                    }
                    primeroSeq = false;
                    Escribir(sb, x);
                }
                sb.Append(']');
                break;
            default:
                throw new NotSupportedException("Tipo no serializable en un evento: " + v.GetType().FullName);
        }
    }

    private static void EscribirTexto(StringBuilder sb, string s)
    {
        sb.Append('"');
        foreach (var c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                default:
                    if (c < 0x20)
                    {
                        sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        sb.Append(c);
                    }
                    break;
            }
        }
        sb.Append('"');
    }

    /// <summary><c>repr(float)</c> de Python: la representación más corta que vuelve al mismo valor.</summary>
    public static string ReprFloat(double d)
    {
        if (double.IsNaN(d))
        {
            return "NaN";
        }
        if (double.IsInfinity(d))
        {
            return d > 0 ? "Infinity" : "-Infinity";
        }
        if (d == 0)
        {
            return double.IsNegative(d) ? "-0.0" : "0.0";
        }
        // "R" da la forma más corta en .NET (p. ej. "1E-05", "123.456"); se extraen dígitos y exponente decimal.
        var r = Math.Abs(d).ToString("R", CultureInfo.InvariantCulture);
        var exp = 0;
        var e = r.IndexOf('E');
        if (e >= 0)
        {
            exp = int.Parse(r.AsSpan(e + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            r = r[..e];
        }
        var punto = r.IndexOf('.');
        var enteros = punto < 0 ? r.Length : punto;
        var digitos = r.Replace(".", "", StringComparison.Ordinal);
        var posicion = enteros + exp;                    // posición de la coma decimal respecto al primer dígito
        var ceros = digitos.Length - digitos.TrimStart('0').Length;
        digitos = digitos[ceros..];
        posicion -= ceros;
        digitos = digitos.TrimEnd('0');
        var exp10 = posicion - 1;
        var sb = new StringBuilder();
        if (d < 0)
        {
            sb.Append('-');
        }
        if (exp10 < -4 || exp10 >= 16)
        {
            sb.Append(digitos[0]);
            if (digitos.Length > 1)
            {
                sb.Append('.').Append(digitos, 1, digitos.Length - 1);
            }
            sb.Append('e').Append(exp10 < 0 ? '-' : '+').Append(Math.Abs(exp10).ToString("00", CultureInfo.InvariantCulture));
        }
        else if (posicion <= 0)
        {
            sb.Append("0.").Append('0', -posicion).Append(digitos);
        }
        else if (posicion >= digitos.Length)
        {
            sb.Append(digitos).Append('0', posicion - digitos.Length).Append(".0");
        }
        else
        {
            sb.Append(digitos, 0, posicion).Append('.').Append(digitos, posicion, digitos.Length - posicion);
        }
        return sb.ToString();
    }
}
