using System.Globalization;

namespace B1Monitor.Backend.Core.Http;

/// <summary>Cadena de consulta con la semántica de <c>urllib.parse.parse_qs</c> (los valores en blanco se descartan).</summary>
public sealed class ConsultaQs
{
    private readonly Dictionary<string, List<string>> _valores = new(StringComparer.Ordinal);

    public ConsultaQs(string? query)
    {
        if (string.IsNullOrEmpty(query))
        {
            return;
        }
        var q = query[0] == '?' ? query[1..] : query;
        foreach (var par in q.Split('&'))
        {
            if (par.Length == 0)
            {
                continue;
            }
            var i = par.IndexOf('=');
            if (i < 0)
            {
                continue; // «a» sin «=» se descarta (keep_blank_values=False)
            }
            var valor = Decodificar(par[(i + 1)..]);
            if (valor.Length == 0)
            {
                continue;
            }
            var clave = Decodificar(par[..i]);
            if (!_valores.TryGetValue(clave, out var lista))
            {
                _valores[clave] = lista = [];
            }
            lista.Add(valor);
        }
    }

    /// <summary>Todas las ocurrencias de cada nombre, para <c>Filters.DesdeQs</c>.</summary>
    public IReadOnlyDictionary<string, string[]> Todos() => _valores.ToDictionary(kv => kv.Key, kv => kv.Value.ToArray());

    public string? Str(string nombre, string? defecto = null) => _valores.TryGetValue(nombre, out var v) ? v[0] : defecto;

    /// <summary>Equivale a <c>float(valor)</c> de Python con retorno al defecto si no es numérico.</summary>
    public double? Float(string nombre, double? defecto = null)
    {
        var s = Str(nombre);
        if (s is null)
        {
            return defecto;
        }
        var t = s.Trim().Replace("_", "", StringComparison.Ordinal);
        // nan/inf/-inf (que Python acepta) y los desbordes no son valores usables en SQLite ni en JSON: se tratan como no numéricos
        return double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d) ? d : defecto;
    }

    /// <summary>Equivale a <c>int(valor)</c> de Python con retorno al defecto si no es un entero.</summary>
    public long? Int(string nombre, long? defecto = null)
    {
        var s = Str(nombre);
        if (s is null)
        {
            return defecto;
        }
        var t = s.Trim().Replace("_", "", StringComparison.Ordinal);
        return long.TryParse(t, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l) ? l : defecto;
    }

    private static string Decodificar(string s)
    {
        try
        {
            return Uri.UnescapeDataString(s.Replace('+', ' '));
        }
        catch (UriFormatException)
        {
            return s;
        }
    }
}
