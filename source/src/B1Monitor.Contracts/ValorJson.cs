using System.Collections;
using System.Text.Json;

namespace B1Monitor.Contracts;

/// <summary>
/// Valores JSON dinámicos tal como los maneja el <c>dict</c> de Python: <c>null</c>, <c>bool</c>, <c>long</c>,
/// <c>double</c>, <c>string</c>, <c>List&lt;object?&gt;</c> y <c>Dictionary&lt;string, object?&gt;</c>.
/// Sirve para los eventos (campos variables) conservando claves ausentes frente a <c>null</c> explícitos.
/// </summary>
public static class ValorJson
{
    public static void Escribir(Utf8JsonWriter w, object? v)
    {
        switch (v)
        {
            case null:
                w.WriteNullValue();
                break;
            case bool b:
                w.WriteBooleanValue(b);
                break;
            case string s:
                w.WriteStringValue(s);
                break;
            case int i:
                w.WriteNumberValue(i);
                break;
            case long l:
                w.WriteNumberValue(l);
                break;
            case double d:
                w.WriteNumberValue(d);
                break;
            case float f:
                w.WriteNumberValue(f);
                break;
            case decimal m:
                w.WriteNumberValue(m);
                break;
            case JsonElement e:
                e.WriteTo(w);
                break;
            case IDictionary<string, object?> dic:
                w.WriteStartObject();
                foreach (var kv in dic)
                {
                    w.WritePropertyName(kv.Key);
                    Escribir(w, kv.Value);
                }
                w.WriteEndObject();
                break;
            case IEnumerable seq:
                w.WriteStartArray();
                foreach (var x in seq)
                {
                    Escribir(w, x);
                }
                w.WriteEndArray();
                break;
            default:
                throw new NotSupportedException("Tipo no serializable en un evento: " + v.GetType().FullName);
        }
    }

    public static object? Convertir(JsonElement e)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
                return null;
            case JsonValueKind.True:
                return true;
            case JsonValueKind.False:
                return false;
            case JsonValueKind.String:
                return e.GetString();
            case JsonValueKind.Number:
                return e.TryGetInt64(out var l) ? (object)l : e.GetDouble();   // sin el cast, ?: promueve el long a double
            case JsonValueKind.Array:
                var lista = new List<object?>(e.GetArrayLength());
                foreach (var x in e.EnumerateArray())
                {
                    lista.Add(Convertir(x));
                }
                return lista;
            default:
                var dic = new Dictionary<string, object?>();
                foreach (var p in e.EnumerateObject())
                {
                    dic[p.Name] = Convertir(p.Value);
                }
                return dic;
        }
    }

    /// <summary>Copia profunda de un valor dinámico (los eventos se mutan tras publicarse; hay que fotografiarlos).</summary>
    public static object? Clonar(object? v) => v switch
    {
        Evento ev => ev.Clonar(),
        IDictionary<string, object?> dic => dic.ToDictionary(kv => kv.Key, kv => Clonar(kv.Value)),
        string => v,
        IEnumerable seq => seq.Cast<object?>().Select(Clonar).ToList(),
        _ => v,
    };

    /// <summary>Igualdad semántica: números por valor (1 == 1.0), objetos sin importar el orden de claves.</summary>
    public static bool Iguales(object? a, object? b)
    {
        if (a is null || b is null)
        {
            return a is null && b is null;
        }
        if (EsNumero(a) && EsNumero(b))
        {
            return Convert.ToDouble(a, System.Globalization.CultureInfo.InvariantCulture)
                   == Convert.ToDouble(b, System.Globalization.CultureInfo.InvariantCulture);
        }
        if (a is string sa && b is string sb)
        {
            return sa == sb;
        }
        if (a is bool ba && b is bool bb)
        {
            return ba == bb;
        }
        if (a is IDictionary<string, object?> da && b is IDictionary<string, object?> db)
        {
            return da.Count == db.Count
                   && da.All(kv => db.TryGetValue(kv.Key, out var o) && Iguales(kv.Value, o));
        }
        if (a is IEnumerable ea && b is IEnumerable eb && a is not string && b is not string)
        {
            var la = ea.Cast<object?>().ToList();
            var lb = eb.Cast<object?>().ToList();
            return la.Count == lb.Count && la.Zip(lb).All(p => Iguales(p.First, p.Second));
        }
        return false;
    }

    private static bool EsNumero(object o) => o is int or long or double or float or decimal;
}
