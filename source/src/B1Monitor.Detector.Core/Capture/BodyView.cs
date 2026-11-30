using System.Globalization;
using System.Text;
using B1Monitor.Contracts;
using B1Monitor.Detector.Core.Http;

namespace B1Monitor.Detector.Core.Capture;

/// <summary>
/// Vista serializable de un cuerpo (CONTRATOS §3): decodifica chunked/gzip/deflate, y lo muestra como <c>text</c> si es UTF-8 y
/// al menos el 90 % de los primeros 4000 caracteres es imprimible; si no, como <c>b64</c>.
/// </summary>
public static class BodyView
{
    public static Dictionary<string, object?> Crear(byte[] datos, IReadOnlyList<KeyValuePair<string, string>>? cabeceras, long tam, bool truncado)
    {
        var hay = cabeceras is { Count: > 0 };
        var ctype = hay ? HttpHeaders.Get(cabeceras!, "content-type") ?? "" : "";
        byte[] crudo;
        string? enc;
        if (hay)
        {
            (crudo, enc) = HttpBody.Decode(datos, cabeceras!);
        }
        else
        {
            crudo = datos;
            enc = null;
        }
        var salida = new Dictionary<string, object?>
        {
            ["size"] = tam, ["truncated"] = truncado, ["ctype"] = ctype, ["encoding"] = enc, ["shown"] = (long)crudo.Length,
        };
        if (crudo.Length == 0)
        {
            salida["enc_kind"] = "text";
            salida["data"] = "";
            return salida;
        }
        string? texto = null;
        try
        {
            texto = new UTF8Encoding(false, true).GetString(crudo);
        }
        catch (DecoderFallbackException)
        {
            // no es UTF-8: se envía en base64
        }
        if (texto is not null && EsMayormenteImprimible(texto))
        {
            salida["enc_kind"] = "text";
            salida["data"] = texto;
            return salida;
        }
        salida["enc_kind"] = "b64";
        salida["data"] = Convert.ToBase64String(crudo);
        return salida;
    }

    private static bool EsMayormenteImprimible(string texto)
    {
        var muestra = 0;
        var imprimibles = 0;
        foreach (var r in texto.EnumerateRunes())
        {
            if (muestra >= 4000)
            {
                break;
            }
            muestra++;
            if (r.Value is '\r' or '\n' or '\t' || EsImprimible(r))
            {
                imprimibles++;
            }
        }
        return imprimibles >= 0.9 * muestra;
    }

    /// <summary>Equivale a <c>str.isprintable()</c> de Python: sin control, formato, sustitutos, uso privado, sin asignar ni separadores (salvo el espacio).</summary>
    private static bool EsImprimible(Rune r)
    {
        if (r.Value == ' ')
        {
            return true;
        }
        return Rune.GetUnicodeCategory(r) is not (UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.Surrogate
            or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned or UnicodeCategory.LineSeparator
            or UnicodeCategory.ParagraphSeparator or UnicodeCategory.SpaceSeparator);
    }
}
