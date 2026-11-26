using System.Text.RegularExpressions;

namespace B1Monitor.Detector.Core.Logs;

/// <summary>
/// Enmascarado de lo que viaja en los <c>perf-trace</c> antes de convertirlo en evento: los valores de las query strings y los
/// literales entre comillas pueden ser datos de negocio. Se sustituyen por <c>?</c>. Los <c>Args=[...]</c> de las funciones no se leen nunca.
/// </summary>
public static partial class PerfTraceMask
{
    [GeneratedRegex(@"[Nn]?'(?:[^']|'')*'")]
    private static partial Regex LiteralTexto();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Blancos();

    [GeneratedRegex(@"(?<=[?&;])([^=&;]+)=([^&;]*)")]
    private static partial Regex ValorQuery();

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9+.-]*://[^/?#]+")]
    private static partial Regex EsquemaYHost();

    /// <summary>Ruta de una URL (sin esquema ni host), con los valores de la query y los literales entre comillas sustituidos por <c>?</c>.</summary>
    public static string Url(string? url, int maximo = 400)
    {
        if (string.IsNullOrEmpty(url))
        {
            return "";
        }
        var t = EsquemaYHost().Replace(url.Trim(), "");
        t = ValorQuery().Replace(t, "$1=?");
        t = LiteralTexto().Replace(t, "'?'");
        return Recortar(Blancos().Replace(t, " ").Trim(), maximo);
    }

    /// <summary>
    /// Mensaje de error de Service Layer sin valores entre comillas simples (pueden ser códigos de cliente, artículos...), sin
    /// caracteres de control, en una línea y recortado. Se conservan los nombres de campo entre comillas dobles y el código «(-NNNN)».
    /// </summary>
    public static string Mensaje(string? mensaje, int maximo = 300)
    {
        if (string.IsNullOrWhiteSpace(mensaje))
        {
            return "";
        }
        var t = LiteralTexto().Replace(mensaje, "'?'");
        var sb = new System.Text.StringBuilder(t.Length);
        foreach (var c in t)
        {
            sb.Append(char.IsControl(c) ? ' ' : c);
        }
        return Recortar(Blancos().Replace(sb.ToString(), " ").Trim(), maximo);
    }

    private static string Recortar(string t, int maximo) => t.Length <= maximo ? t : t[..(maximo - 1)] + "…";
}
