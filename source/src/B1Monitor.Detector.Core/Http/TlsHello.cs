using System.Text;

namespace B1Monitor.Detector.Core.Http;

/// <summary>Resultado de analizar un ClientHello: versión del record y SNI (si lo lleva).</summary>
public sealed record TlsHelloInfo(string Version, string? Sni);

/// <summary>
/// Detección de TLS por los primeros bytes. Port de <c>httpparse.tls_client_hello_info</c> y de
/// <c>tdsparse._is_tls/_find_tls</c>. Nunca lanza: una entrada truncada o basura da <c>null</c> / -1.
/// </summary>
public static class TlsHello
{
    /// <summary>Python lee rebanadas <c>b[p:p+n]</c> sin fallar: lo que falta se ignora (0 bytes = 0).</summary>
    private static int Be(ReadOnlySpan<byte> b, int p, int n)
    {
        var v = 0;
        for (var i = p; i < p + n && i < b.Length; i++)
        {
            v = (v << 8) | b[i];
        }
        return v;
    }

    /// <summary>Analiza un ClientHello; <c>null</c> si no lo es o está tan truncado que no se puede recorrer.</summary>
    public static TlsHelloInfo? ClientHelloInfo(ReadOnlySpan<byte> b)
    {
        if (b.Length < 45 || b[0] != 0x16 || b[5] != 1)
        {
            return null;
        }
        // Posiciones en long: las longitudes del hello pueden sumar más que un int de entrada hostil (máx. ~3 * 65 KB).
        long p = 43;
        p += 1 + b[(int)p];
        p += 2 + Be(b, (int)p, 2);
        if (p >= b.Length) { return null; }   // b[p] fuera de rango: IndexError en Python
        p += 1 + b[(int)p];
        var extEnd = p + 2 + Be(b, (int)p, 2);
        p += 2;
        var version = Be(b, 1, 2) switch
        {
            0x0301 => "TLS1.0",
            0x0302 => "TLS1.1",
            0x0303 => "TLS1.2/1.3",
            _ => "TLS",
        };
        string? sni = null;
        var limit = Math.Min(extEnd, b.Length);
        while (p + 4 <= limit)
        {
            var et = Be(b, (int)p, 2);
            var el = Be(b, (int)p + 2, 2);
            if (et == 0 && el > 5)
            {
                var nl = Be(b, (int)p + 7, 2);
                var ini = (int)p + 9;
                var fin = (int)Math.Min((long)ini + nl, b.Length);
                sni = ini >= fin ? string.Empty : DecodificarAscii(b[ini..fin]);
                break;
            }
            p += 4 + el;
        }
        return new TlsHelloInfo(version, sni);
    }

    /// <summary>ASCII con «replace»: todo byte &gt; 127 pasa a U+FFFD (igual que <c>decode("ascii","replace")</c>).</summary>
    private static string DecodificarAscii(ReadOnlySpan<byte> bytes)
    {
        var sb = new StringBuilder(bytes.Length);
        foreach (var c in bytes)
        {
            sb.Append(c < 0x80 ? (char)c : '�');
        }
        return sb.ToString();
    }

    /// <summary>True si empieza como un record TLS (tipo 20-23, versión mayor 3, menor 0-4).</summary>
    public static bool IsTls(ReadOnlySpan<byte> data) =>
        data.Length >= 3 && data[0] is >= 0x14 and <= 0x17 && data[1] == 3 && data[2] <= 4;

    /// <summary>Offset del primer record TLS, o -1. Ignora hasta 64 NULs de relleno al inicio y busca en los primeros 128 bytes.</summary>
    public static int FindTls(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
        {
            return -1;
        }
        var i = 0;
        var n = Math.Min(data.Length, 64);
        while (i < n && data[i] == 0)
        {
            i++;
        }
        if (IsTls(data[i..]))
        {
            return i;
        }
        // Búsqueda corta (TCP puede juntar basura + ClientHello)
        var limit = Math.Min(data.Length - 3, 128);
        for (var j = i; j <= Math.Max(i, limit); j++)
        {
            if (j <= data.Length && IsTls(data[j..]))
            {
                return j;
            }
        }
        return -1;
    }
}
