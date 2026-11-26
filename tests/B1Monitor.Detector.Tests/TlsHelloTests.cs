using B1Monitor.Detector.Core.Http;

namespace B1Monitor.Detector.Tests;

public class TlsHelloTests
{
    /// <summary>ClientHello sintético mínimo con SNI (misma estructura que usa el generador golden).</summary>
    private static byte[] Hello(string sni)
    {
        var nombre = System.Text.Encoding.ASCII.GetBytes(sni);
        var ext = new List<byte>
        {
            0, 0, (byte)((nombre.Length + 5) >> 8), (byte)(nombre.Length + 5),
            (byte)((nombre.Length + 3) >> 8), (byte)(nombre.Length + 3), 0, (byte)(nombre.Length >> 8), (byte)nombre.Length,
        };
        ext.AddRange(nombre);
        var cuerpo = new List<byte> { 3, 3 };
        cuerpo.AddRange(Enumerable.Range(0, 32).Select(i => (byte)i));
        cuerpo.Add(0);
        cuerpo.AddRange([0, 4, 0x13, 1, 0xc0, 0x2f, 1, 0, (byte)(ext.Count >> 8), (byte)ext.Count]);
        cuerpo.AddRange(ext);
        var hs = new List<byte> { 1, (byte)(cuerpo.Count >> 16), (byte)(cuerpo.Count >> 8), (byte)cuerpo.Count };
        hs.AddRange(cuerpo);
        var rec = new List<byte> { 0x16, 3, 1, (byte)(hs.Count >> 8), (byte)hs.Count };
        rec.AddRange(hs);
        return [.. rec];
    }

    [Fact]
    public void ExtraeSniYVersion()
    {
        var r = TlsHello.ClientHelloInfo(Hello("sap.example.com"));
        Assert.NotNull(r);
        Assert.Equal("sap.example.com", r.Sni);
        Assert.Equal("TLS1.0", r.Version);
    }

    [Fact]
    public void BasuraDaNull()
    {
        Assert.Null(TlsHello.ClientHelloInfo([]));
        Assert.Null(TlsHello.ClientHelloInfo("GET / HTTP/1.1\r\nHost: a\r\n\r\n"u8.ToArray()));
        Assert.Null(TlsHello.ClientHelloInfo(new byte[100]));
    }

    [Fact]
    public void TruncarEnCualquierPuntoNuncaLanza()
    {
        var hello = Hello("trunca.example.com");
        for (var n = 0; n <= hello.Length; n++)
        {
            var r = TlsHello.ClientHelloInfo(hello.AsSpan(0, n));
            Assert.True(n >= 45 || r is null);
        }
    }

    [Fact]
    public void FuzzDe1000EntradasNoLanza()
    {
        var rng = new Random(1234);
        var valido = Hello("fuzz.example");
        for (var i = 0; i < 1000; i++)
        {
            byte[] b;
            if (i % 2 == 0)
            {
                b = new byte[rng.Next(0, 200)];
                rng.NextBytes(b);
            }
            else
            {
                b = (byte[])valido.Clone();
                for (var k = 0; k < 4; k++)
                {
                    b[rng.Next(b.Length)] = (byte)rng.Next(256);
                }
                b = b[..rng.Next(b.Length + 1)];
            }
            _ = TlsHello.ClientHelloInfo(b);
            _ = TlsHello.FindTls(b);
            _ = TlsHello.IsTls(b);
        }
    }

    [Fact]
    public void FindTlsIgnoraNulsYBusca()
    {
        var h = Hello("a.b");
        Assert.Equal(0, TlsHello.FindTls(h));
        Assert.Equal(5, TlsHello.FindTls([.. new byte[5], .. h]));
        Assert.Equal(10, TlsHello.FindTls([.. "garbage..."u8.ToArray(), .. h]));
        Assert.Equal(-1, TlsHello.FindTls([]));
        Assert.Equal(-1, TlsHello.FindTls(new byte[100]));
        Assert.False(TlsHello.IsTls([0x16, 3, 5]));
        Assert.True(TlsHello.IsTls([0x17, 3, 4]));
    }
}
