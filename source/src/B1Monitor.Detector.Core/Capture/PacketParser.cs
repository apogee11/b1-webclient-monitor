using System.Buffers.Binary;

namespace B1Monitor.Detector.Core.Capture;

/// <summary>Un segmento TCP sobre IPv4 ya decodificado (los bytes de carga son una vista del paquete original).</summary>
public readonly ref struct Segmento
{
    public uint Origen { get; init; }

    public uint Destino { get; init; }

    public int PuertoOrigen { get; init; }

    public int PuertoDestino { get; init; }

    public uint Seq { get; init; }

    public byte Flags { get; init; }

    public ReadOnlySpan<byte> Carga { get; init; }

    public bool Syn => (Flags & 2) != 0;

    public bool Fin => (Flags & 1) != 0;

    public bool Rst => (Flags & 4) != 0;

    public bool Ack => (Flags & 16) != 0;
}

public static class PacketParser
{
    /// <summary>
    /// Decodifica un paquete IPv4 completo (con cabecera IP). Devuelve <c>false</c> si no es TCP, es un fragmento o está
    /// truncado. Las IPs van como entero en orden de red leído en big endian (<c>192.168.0.1</c> = 0xC0A80001).
    /// </summary>
    public static bool TryParse(ReadOnlySpan<byte> d, out Segmento seg)
    {
        seg = default;
        if (d.Length < 40 || d[9] != 6)
        {
            return false;
        }
        var ihl = (d[0] & 15) * 4;
        if (ihl < 20 || d.Length < ihl + 20)
        {
            return false;
        }
        if ((d[6] & 0x3F) != 0 || d[7] != 0)        // fragmento IP: se ignora
        {
            return false;
        }
        var total = (d[2] << 8) | d[3];
        var off = (d[ihl + 12] >> 4) * 4;
        var inicio = ihl + off;
        var fin = total != 0 ? Math.Min(total, d.Length) : d.Length;
        var carga = inicio < fin ? d[inicio..fin] : ReadOnlySpan<byte>.Empty;
        seg = new Segmento
        {
            Origen = BinaryPrimitives.ReadUInt32BigEndian(d[12..16]),
            Destino = BinaryPrimitives.ReadUInt32BigEndian(d[16..20]),
            PuertoOrigen = (d[ihl] << 8) | d[ihl + 1],
            PuertoDestino = (d[ihl + 2] << 8) | d[ihl + 3],
            Seq = BinaryPrimitives.ReadUInt32BigEndian(d[(ihl + 4)..(ihl + 8)]),
            Flags = d[ihl + 13],
            Carga = carga,
        };
        return true;
    }

    public static string IpATexto(uint ip) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{ip >> 24}.{(ip >> 16) & 255}.{(ip >> 8) & 255}.{ip & 255}");

    public static uint TextoAIp(string ip)
    {
        var p = ip.Split('.');
        if (p.Length != 4)
        {
            throw new FormatException("Invalid IPv4: " + ip);
        }
        return (uint)((byte.Parse(p[0]) << 24) | (byte.Parse(p[1]) << 16) | (byte.Parse(p[2]) << 8) | byte.Parse(p[3]));
    }
}
