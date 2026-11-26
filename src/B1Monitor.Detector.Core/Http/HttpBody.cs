using System.IO.Compression;

namespace B1Monitor.Detector.Core.Http;

/// <summary>Resultado de intentar leer un cuerpo <c>Transfer-Encoding: chunked</c> de un búfer.</summary>
public enum ChunkedEstado
{
    /// <summary>Falta data: hay que esperar más bytes.</summary>
    Incompleto,

    /// <summary>Cuerpo completo (incluidos los trailers); <c>consumed</c> es lo que ocupa en el búfer.</summary>
    Completo,

    /// <summary>Tamaño de trozo ilegible: se da por terminado consumiendo todo el búfer (como el Python).</summary>
    Corrupto,
}

/// <summary>Quitar chunked y descomprimir cuerpos (equivale a <c>dechunk</c> y <c>decode_body</c> del detector Python).</summary>
public static class HttpBody
{
    /// <summary>Tope de salida al descomprimir (16 MB), igual que el <c>max_length</c> del Python.</summary>
    internal const int MaxDescomprimido = 16 * 1024 * 1024;

    /// <summary>
    /// Lee un cuerpo chunked entero. Devuelve <c>null</c> si está incompleto; si no, el cuerpo y los bytes consumidos
    /// (un tamaño de trozo ilegible devuelve lo leído hasta ahí y consume todo el búfer).
    /// </summary>
    public static (byte[] Body, int Consumed)? Dechunk(ReadOnlySpan<byte> buf)
    {
        var segs = new List<(int Off, int Len)>();
        var estado = ScanChunked(buf, segs, out var consumed);
        if (estado == ChunkedEstado.Incompleto)
        {
            return null;
        }
        return (Juntar(buf, segs), consumed);
    }

    /// <summary>Copia los segmentos de datos de los trozos a un único arreglo.</summary>
    internal static byte[] Juntar(ReadOnlySpan<byte> buf, List<(int Off, int Len)> segs)
    {
        long total = 0;
        foreach (var (_, len) in segs)
        {
            total += len;
        }
        var res = new byte[total];
        var p = 0;
        foreach (var (off, len) in segs)
        {
            buf.Slice(off, len).CopyTo(res.AsSpan(p));
            p += len;
        }
        return res;
    }

    /// <summary>
    /// Recorre los trozos chunked sin copiar datos: anota en <paramref name="segs"/> dónde están los bytes de cada trozo.
    /// Mismo algoritmo y mismos límites que <c>dechunk</c> (extensiones tras «;», trailers hasta una línea vacía).
    /// </summary>
    internal static ChunkedEstado ScanChunked(ReadOnlySpan<byte> buf, List<(int Off, int Len)> segs, out int consumed)
    {
        consumed = 0;
        var pos = 0;
        while (true)
        {
            var i = buf[pos..].IndexOf("\r\n"u8);
            if (i < 0)
            {
                return ChunkedEstado.Incompleto;
            }
            i += pos;
            if (!TryTamanoHex(buf[pos..i], out var size))
            {
                consumed = buf.Length;
                return ChunkedEstado.Corrupto;
            }
            pos = i + 2;
            if (size == 0)
            {
                if (buf.Length >= pos + 2 && buf[pos] == (byte)'\r' && buf[pos + 1] == (byte)'\n')
                {
                    consumed = pos + 2;
                    return ChunkedEstado.Completo;
                }
                var j = buf[(pos - 2)..].IndexOf("\r\n\r\n"u8); // trailers
                if (j < 0)
                {
                    return ChunkedEstado.Incompleto;
                }
                consumed = pos - 2 + j + 4;
                return ChunkedEstado.Completo;
            }
            if (buf.Length < (long)pos + size + 2)
            {
                return ChunkedEstado.Incompleto;
            }
            segs.Add((pos, (int)size));
            pos += (int)size + 2;
        }
    }

    /// <summary>
    /// Tamaño de trozo: lo anterior al primer «;» (extensión), sin espacios ASCII, en hexadecimal; vacío vale 0.
    /// Desborda hacia <c>long.MaxValue</c> (el Python usa enteros sin límite y acaba en «incompleto»).
    /// </summary>
    private static bool TryTamanoHex(ReadOnlySpan<byte> linea, out long size)
    {
        size = 0;
        var pc = linea.IndexOf((byte)';');
        if (pc >= 0)
        {
            linea = linea[..pc];
        }
        while (linea.Length > 0 && EsEspacioBytes(linea[0]))
        {
            linea = linea[1..];
        }
        while (linea.Length > 0 && EsEspacioBytes(linea[^1]))
        {
            linea = linea[..^1];
        }
        foreach (var c in linea)
        {
            int d = c switch
            {
                >= (byte)'0' and <= (byte)'9' => c - '0',
                >= (byte)'a' and <= (byte)'f' => c - 'a' + 10,
                >= (byte)'A' and <= (byte)'F' => c - 'A' + 10,
                _ => -1,
            };
            if (d < 0)
            {
                return false;
            }
            size = size > (long.MaxValue - d) / 16 ? long.MaxValue : (size * 16) + d;
        }
        return true;
    }

    /// <summary>Espacios que recorta <c>bytes.strip()</c>: espacio, \t, \n, \r, \v, \f.</summary>
    private static bool EsEspacioBytes(byte c) => c is (byte)' ' or (byte)'\t' or (byte)'\n' or (byte)'\r' or 0x0B or 0x0C;

    /// <summary>
    /// Descomprime según <c>Content-Encoding</c> (gzip, x-gzip, deflate). Devuelve el cuerpo y la codificación usada:
    /// sin cabecera vale <c>null</c>; si no se pudo descomprimir devuelve los datos originales y «enc(error)».
    /// </summary>
    public static (byte[] Raw, string? Enc) Decode(byte[] data, IReadOnlyList<KeyValuePair<string, string>> hdrs)
    {
        var enc = (HttpHeaders.Get(hdrs, "content-encoding") ?? "").ToLowerInvariant();
        if (data.Length > 0 && enc is "gzip" or "x-gzip" or "deflate")
        {
            // 1.º zlib o gzip con autodetección (wbits 47); 2.º deflate crudo (-15).
            var r = Inflar(data, esGzipOZlib: true) ?? Inflar(data, esGzipOZlib: false);
            return r is null ? (data, enc + "(error)") : (r, enc);
        }
        return (data, enc.Length > 0 ? enc : null);
    }

    /// <summary>Descomprime hasta <see cref="MaxDescomprimido"/> bytes; <c>null</c> si los datos están corruptos.</summary>
    private static byte[]? Inflar(byte[] data, bool esGzipOZlib)
    {
        try
        {
            using var entrada = new MemoryStream(data, writable: false);
            using Stream z = !esGzipOZlib
                ? new DeflateStream(entrada, CompressionMode.Decompress)
                : data.Length >= 2 && data[0] == 0x1f && data[1] == 0x8b
                    ? new GZipStream(entrada, CompressionMode.Decompress)
                    : new ZLibStream(entrada, CompressionMode.Decompress);
            using var salida = new MemoryStream();
            var tmp = new byte[16 * 1024];
            while (salida.Length < MaxDescomprimido)
            {
                var n = z.Read(tmp, 0, (int)Math.Min(tmp.Length, MaxDescomprimido - salida.Length));
                if (n == 0)
                {
                    break;
                }
                salida.Write(tmp, 0, n);
            }
            return salida.ToArray();
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }
}
