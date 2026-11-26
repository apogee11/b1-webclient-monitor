using System.Text;

namespace B1Monitor.Detector.Core.Http;

/// <summary>
/// Reconocimiento del comienzo de un mensaje HTTP/1.x (equivale a las expresiones regulares REQ_RE/REQ_FIND/RES_RE/RES_FIND
/// del detector Python, sin expresiones regulares ni asignaciones).
/// </summary>
public static class HttpDetect
{
    private static readonly byte[][] Metodos =
    [
        "GET "u8.ToArray(), "POST "u8.ToArray(), "PUT "u8.ToArray(), "DELETE "u8.ToArray(), "PATCH "u8.ToArray(),
        "HEAD "u8.ToArray(), "OPTIONS "u8.ToArray(), "CONNECT "u8.ToArray(), "TRACE "u8.ToArray(), "PROPFIND "u8.ToArray(),
    ];

    private static ReadOnlySpan<byte> PrefijoRespuesta => "HTTP/1."u8;

    /// <summary>¿Empieza como una línea de petición (<c>MÉTODO destino HTTP/1.x\r\n</c>)?</summary>
    public static bool LooksHttpRequest(ReadOnlySpan<byte> b) => RequestAt(b, 0);

    /// <summary>¿Empieza como una línea de estado (<c>HTTP/1.x ddd ...\r\n</c>)?</summary>
    public static bool LooksHttpResponse(ReadOnlySpan<byte> b) => ResponseAt(b, 0);

    /// <summary>Primera posición donde empieza una línea de petición, o -1 (como <c>REQ_FIND.search</c>).</summary>
    public static int FindRequest(ReadOnlySpan<byte> b)
    {
        for (var i = 0; i < b.Length; i++)
        {
            if (RequestAt(b, i))
            {
                return i;
            }
        }
        return -1;
    }

    /// <summary>Primera posición donde empieza una línea de estado, o -1 (como <c>RES_FIND.search</c>).</summary>
    public static int FindResponse(ReadOnlySpan<byte> b)
    {
        for (var i = 0; i < b.Length; i++)
        {
            if (b[i] == (byte)'H' && ResponseAt(b, i))
            {
                return i;
            }
        }
        return -1;
    }

    /// <summary>Coincidencia anclada en <paramref name="pos"/> con <c>METODO \S+ HTTP/1\.[01]\r\n</c>.</summary>
    internal static bool RequestAt(ReadOnlySpan<byte> b, int pos)
    {
        var resto = b[pos..];
        var p = -1;
        foreach (var m in Metodos)
        {
            if (resto.StartsWith(m))
            {
                p = m.Length;
                break;
            }
        }
        if (p < 0)
        {
            return false;
        }
        var ini = p;
        while (p < resto.Length && !EsEspacioAscii(resto[p]))
        {
            p++;
        }
        // \S+ exige al menos un carácter y la siguiente posición debe ser el espacio literal.
        if (p == ini || p >= resto.Length || resto[p] != (byte)' ')
        {
            return false;
        }
        return resto[(p + 1)..].StartsWith("HTTP/1."u8) && resto.Length >= p + 1 + 7 + 3
            && (resto[p + 8] == (byte)'0' || resto[p + 8] == (byte)'1')
            && resto[p + 9] == (byte)'\r' && resto[p + 10] == (byte)'\n';
    }

    /// <summary>Coincidencia anclada en <paramref name="pos"/> con <c>HTTP/1\.[01] \d{3}[^\r\n]*\r\n</c>.</summary>
    internal static bool ResponseAt(ReadOnlySpan<byte> b, int pos)
    {
        var resto = b[pos..];
        if (!resto.StartsWith(PrefijoRespuesta) || resto.Length < 12)
        {
            return false;
        }
        if ((resto[7] != (byte)'0' && resto[7] != (byte)'1') || resto[8] != (byte)' ')
        {
            return false;
        }
        for (var i = 9; i < 12; i++)
        {
            if (resto[i] is < (byte)'0' or > (byte)'9')
            {
                return false;
            }
        }
        var p = 12;
        while (p < resto.Length && resto[p] != (byte)'\r' && resto[p] != (byte)'\n')
        {
            p++;
        }
        return p + 1 < resto.Length && resto[p] == (byte)'\r' && resto[p + 1] == (byte)'\n';
    }

    /// <summary>Espacio ASCII de las expresiones regulares de bytes de Python: <c>[ \t\n\r\f\v]</c>.</summary>
    private static bool EsEspacioAscii(byte c) => c is (byte)' ' or (byte)'\t' or (byte)'\n' or (byte)'\r' or 0x0C or 0x0B;

    /// <summary>Texto latin-1 (cada byte un carácter), como <c>bytes.decode("latin-1")</c>.</summary>
    internal static string Latin1(ReadOnlySpan<byte> b) => Encoding.Latin1.GetString(b);
}
