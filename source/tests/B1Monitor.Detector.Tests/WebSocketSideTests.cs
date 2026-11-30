using System.IO.Compression;
using B1Monitor.Detector.Core.Http;

namespace B1Monitor.Detector.Tests;

public class WebSocketSideTests
{
    private static byte[] Frame(int op, byte[] payload, bool fin = true, bool rsv1 = false, byte[]? clave = null)
    {
        var l = new List<byte> { (byte)((fin ? 0x80 : 0) | (rsv1 ? 0x40 : 0) | op) };
        var m = clave is null ? 0 : 0x80;
        if (payload.Length < 126)
        {
            l.Add((byte)(m | payload.Length));
        }
        else
        {
            l.AddRange([(byte)(m | 126), (byte)(payload.Length >> 8), (byte)payload.Length]);
        }
        if (clave is not null)
        {
            l.AddRange(clave);
        }
        l.AddRange(clave is null ? payload : payload.Select((c, i) => (byte)(c ^ clave[i % 4])));
        return [.. l];
    }

    private static byte[] Deflate(byte[] datos)
    {
        using var ms = new MemoryStream();
        using (var d = new DeflateStream(ms, CompressionLevel.Optimal, true))
        {
            d.Write(datos);
        }
        return ms.ToArray();
    }

    private static List<(string Op, string Texto, long Size, string? Note)> Correr(byte[] entrada, int trozo, bool deflate = false, int maxBody = 1000)
    {
        var l = new List<(string, string, long, string?)>();
        var side = new WebSocketSide((op, p, s, n, _) => l.Add((op, System.Text.Encoding.UTF8.GetString(p), s, n)), maxBody, deflate);
        for (var i = 0; i < entrada.Length; i += trozo)
        {
            side.Feed(entrada.AsSpan(i, Math.Min(trozo, entrada.Length - i)), 1);
        }
        return l;
    }

    [Theory]
    [InlineData(1000)]
    [InlineData(1)]
    [InlineData(3)]
    public void TextoFragmentadoConPingEnMedio(int trozo)
    {
        byte[] a = [.. Frame(1, "uno "u8.ToArray(), fin: false), .. Frame(9, "p"u8.ToArray()), .. Frame(0, "dos"u8.ToArray(), clave: [1, 2, 3, 4])];
        var r = Correr(a, trozo);
        Assert.Equal([("ping", "p", 1L, null), ("text", "uno dos", 7L, null)], r);
    }

    [Theory]
    [InlineData(1000)]
    [InlineData(1)]
    public void DeflateYPlanoDanElMismoMensaje(int trozo)
    {
        var texto = System.Text.Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("SAP B1 ", 40)));
        var r = Correr(Frame(1, Deflate(texto), rsv1: true), trozo, deflate: true);
        var p = Correr(Frame(1, texto), trozo);
        Assert.Equal(p, r);
    }

    [Fact]
    public void DeflateCorruptoDejaNota()
    {
        var r = Correr(Frame(1, [0xff, 0xff, 0xff, 0xff, 1, 2], rsv1: true), 100, deflate: true);
        Assert.Single(r);
        Assert.Equal("permessage-deflate: could not decompress", r[0].Note);
        Assert.Equal(6, r[0].Size);
    }

    [Fact]
    public void RecortaAMaxBodyPeroConservaElTamano()
    {
        var r = Correr(Frame(2, new byte[50]), 100, maxBody: 10);
        Assert.Equal(("binary", new string('\0', 10), 50L), (r[0].Op, r[0].Texto, r[0].Size));
    }

    [Fact]
    public void FrameDeMasDe64MiBMataElLado()
    {
        byte[] a = [0x82, 0x7f, 0, 0, 0, 0, 4, 1, 0, 0, .. Frame(1, "x"u8.ToArray())];
        Assert.Empty(Correr(a, 100));
    }
}
