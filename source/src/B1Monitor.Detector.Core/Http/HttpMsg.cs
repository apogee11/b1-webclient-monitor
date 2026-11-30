using System.Text;

namespace B1Monitor.Detector.Core.Http;

/// <summary>Un mensaje HTTP completo (petición o respuesta) ya separado en línea inicial, cabeceras y cuerpo.</summary>
/// <param name="Start">Línea inicial tal cual (sin CRLF), decodificada como latin-1.</param>
/// <param name="Hdrs">Cabeceras en orden, con nombre y valor recortados; se conservan duplicadas.</param>
/// <param name="Body">Cuerpo ya sin chunked, recortado a <c>maxBody</c> bytes.</param>
/// <param name="BodySize">Tamaño real del cuerpo (antes de recortar).</param>
/// <param name="Trunc">El cuerpo se recortó (<c>BodySize &gt; Body.Length</c>).</param>
/// <param name="TsStart">Instante en que llegó el primer byte del mensaje.</param>
/// <param name="TsEnd">Instante en que se completó el mensaje.</param>
public sealed record HttpMsg(
    string Start,
    IReadOnlyList<KeyValuePair<string, string>> Hdrs,
    byte[] Body,
    long BodySize,
    bool Trunc,
    double TsStart,
    double TsEnd);

/// <summary>Utilidades de cabeceras HTTP.</summary>
public static class HttpHeaders
{
    /// <summary>Valor de la primera cabecera con ese nombre (sin distinguir mayúsculas), o <c>null</c> (equivale a <c>hget</c>).</summary>
    public static string? Get(IReadOnlyList<KeyValuePair<string, string>> hdrs, string name)
    {
        var buscado = name.ToLowerInvariant();
        foreach (var kv in hdrs)
        {
            if (kv.Key.ToLowerInvariant() == buscado)
            {
                return kv.Value;
            }
        }
        return null;
    }

    /// <summary>
    /// Separa la cabecera (hasta antes del <c>\r\n\r\n</c>) en línea inicial y pares nombre/valor
    /// (equivale a <c>parse_head</c>): latin-1, solo las líneas con «:» y recorte al estilo <c>str.strip()</c> de Python.
    /// </summary>
    public static (string Start, List<KeyValuePair<string, string>> Hdrs) ParseHead(ReadOnlySpan<byte> raw)
    {
        var lineas = Encoding.Latin1.GetString(raw).Split("\r\n");
        var hdrs = new List<KeyValuePair<string, string>>(lineas.Length);
        for (var i = 1; i < lineas.Length; i++)
        {
            var ln = lineas[i];
            var dosPuntos = ln.IndexOf(':');
            if (dosPuntos >= 0)
            {
                hdrs.Add(new(StripPy(ln[..dosPuntos]), StripPy(ln[(dosPuntos + 1)..])));
            }
        }
        return (lineas[0], hdrs);
    }

    /// <summary>Espacio según <c>str.isspace()</c> de Python dentro de latin-1 (incluye 0x1C-0x1F, 0x85 y 0xA0).</summary>
    private static bool EsEspacioPy(char c) => c is >= '\t' and <= '\r' or >= '\x1c' and <= ' ' or '\x85' or '\xa0';

    /// <summary>Recorte equivalente a <c>str.strip()</c> de Python para texto latin-1.</summary>
    internal static string StripPy(string s)
    {
        var a = 0;
        var b = s.Length;
        while (a < b && EsEspacioPy(s[a]))
        {
            a++;
        }
        while (b > a && EsEspacioPy(s[b - 1]))
        {
            b--;
        }
        return s[a..b];
    }
}
