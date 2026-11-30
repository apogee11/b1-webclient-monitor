using System.IO.Compression;
using System.Text;
using B1Monitor.Detector.Core.Http;

namespace B1Monitor.Detector.Tests;

public class HttpSideTests
{
    private static byte[] B(string s) => Encoding.Latin1.GetBytes(s);

    private static List<HttpMsg> Alimentar(bool peticion, int maxBody, params string[] trozos)
    {
        var msgs = new List<HttpMsg>();
        var lado = new HttpSide(peticion, maxBody, msgs.Add);
        var t = 0.0;
        foreach (var tr in trozos)
        {
            lado.Feed(B(tr), t += 1);
        }
        return msgs;
    }

    [Fact]
    public void Peticion_ConContentLength_SeEmiteAlCompletarse()
    {
        var msgs = Alimentar(true, 1000, "POST /a HTTP/1.1\r\nHost: h\r\nContent-Length: 5\r\n\r\nab", "cde");
        var m = Assert.Single(msgs);
        Assert.Equal("POST /a HTTP/1.1", m.Start);
        Assert.Equal("abcde"u8.ToArray(), m.Body);
        Assert.Equal(1.0, m.TsStart);
        Assert.Equal(2.0, m.TsEnd);
    }

    [Fact]
    public void Respuesta_Chunked_ConExtensionesYTrailers()
    {
        var msgs = Alimentar(false, 1000, "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n3;x=1\r\nabc\r\n2\r\nde\r\n0\r\nT: 1\r\n\r\n");
        Assert.Equal("abcde"u8.ToArray(), Assert.Single(msgs).Body);
    }

    [Fact]
    public void CuerpoMayorQueMaxBody_SeRecortaYSeMarcaTrunc()
    {
        var m = Assert.Single(Alimentar(false, 4, "HTTP/1.1 200 OK\r\nContent-Length: 10\r\n\r\n0123456789"));
        Assert.Equal("0123"u8.ToArray(), m.Body);
        Assert.Equal(10, m.BodySize);
        Assert.True(m.Trunc);
    }

    [Theory]
    [InlineData("HTTP/1.1 204 No Content\r\nContent-Length: 9\r\n\r\n")]
    [InlineData("HTTP/1.1 304 Not Modified\r\nContent-Length: 9\r\n\r\n")]
    public void Respuestas204Y304_NoTienenCuerpo(string texto)
    {
        var m = Assert.Single(Alimentar(false, 100, texto));
        Assert.Empty(m.Body);
    }

    [Fact]
    public void RespuestaAHead_NoTieneCuerpo()
    {
        var msgs = new List<HttpMsg>();
        var lado = new HttpSide(false, 100, msgs.Add) { MethodForRes = "HEAD" };
        lado.Feed(B("HTTP/1.1 200 OK\r\nContent-Length: 50\r\n\r\n"), 1);
        Assert.Empty(Assert.Single(msgs).Body);
    }

    [Fact]
    public void Continue100_SeIgnora()
    {
        var m = Assert.Single(Alimentar(false, 100, "HTTP/1.1 100 Continue\r\n\r\nHTTP/1.1 200 OK\r\nContent-Length: 1\r\n\r\nx"));
        Assert.StartsWith("HTTP/1.1 200", m.Start, StringComparison.Ordinal);
    }

    [Fact]
    public void SinLongitud_LaRespuestaTerminaAlCerrar()
    {
        var msgs = new List<HttpMsg>();
        var lado = new HttpSide(false, 100, msgs.Add);
        lado.Feed(B("HTTP/1.1 200 OK\r\n\r\nhasta el "), 1);
        lado.Feed(B("final"), 2);
        Assert.Empty(msgs);
        lado.Close(3);
        var m = Assert.Single(msgs);
        Assert.Equal("hasta el final"u8.ToArray(), m.Body);
        Assert.Equal(3, m.TsEnd);
    }

    [Fact]
    public void Resincroniza_TrasUnHuecoYAlEmpezarAMitad()
    {
        var msgs = new List<HttpMsg>();
        var lado = new HttpSide(true, 100, msgs.Add);
        lado.Feed(B("cola de un cuerpo anterior que no se ve entero GET /x HTTP/1.1\r\n\r\n"), 1);
        lado.Gap();
        lado.Feed(B("basura GET /y HTTP/1.1\r\n\r\n"), 2);
        Assert.Equal(["GET /x HTTP/1.1", "GET /y HTTP/1.1"], msgs.Select(m => m.Start));
    }

    [Fact]
    public void Dead_DetieneElParseoYPermiteRecuperarLoPendiente()
    {
        HttpSide? lado = null;
        var n = 0;
        lado = new HttpSide(false, 100, _ =>
        {
            n++;
            lado!.Dead = true;
        });
        lado.Feed(B("HTTP/1.1 101 Switching Protocols\r\n\r\n\u0081\u0002Hi"), 1);
        Assert.Equal(1, n);
        Assert.Equal(B("\u0081\u0002Hi"), lado.TakePending());
        Assert.Equal(0, lado.PendingLength);
    }

    [Fact]
    public void CabeceraSinTerminadorMayorDe256K_SeDescarta()
    {
        var msgs = new List<HttpMsg>();
        var lado = new HttpSide(true, 100, msgs.Add);
        lado.Feed(B("GET /x HTTP/1.1\r\nX: " + new string('a', 300_000)), 1);
        Assert.Equal(0, lado.PendingLength);
        lado.Feed(B("GET /y HTTP/1.1\r\n\r\n"), 2);
        Assert.Equal("GET /y HTTP/1.1", Assert.Single(msgs).Start);
    }

    [Fact]
    public void Cabeceras_RecortanEspaciosYConservanDuplicadas()
    {
        var m = Assert.Single(Alimentar(true, 10, "GET / HTTP/1.1\r\nA:  1 \r\nsin\r\na: 2\r\nB:x:y\r\n\r\n"));
        Assert.Equal(["A=1", "a=2", "B=x:y"], m.Hdrs.Select(h => $"{h.Key}={h.Value}"));
        Assert.Equal("1", HttpHeaders.Get(m.Hdrs, "A"));
        Assert.Null(HttpHeaders.Get(m.Hdrs, "z"));
    }

    [Fact]
    public void Dechunk_IncompletoDevuelveNull_YCorruptoConsumeTodo()
    {
        Assert.Null(HttpBody.Dechunk("3\r\nab"u8));
        var (cuerpo, usado) = HttpBody.Dechunk("1\r\na\r\nZZ\r\nresto"u8)!.Value;
        Assert.Equal("a"u8.ToArray(), cuerpo);
        Assert.Equal(15, usado);
    }

    [Fact]
    public void Decode_GzipDeflateYErrores()
    {
        static List<KeyValuePair<string, string>> Enc(string e) => [new("Content-Encoding", e)];
        var texto = "hola hola hola hola"u8.ToArray();
        using var ms = new MemoryStream();
        using (var g = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        {
            g.Write(texto);
        }
        var ok = HttpBody.Decode(ms.ToArray(), Enc("GZIP"));
        Assert.Equal("gzip", ok.Enc);
        Assert.Equal(texto, ok.Raw);
        var roto = HttpBody.Decode("no es gzip"u8.ToArray(), Enc("gzip"));
        Assert.Equal("gzip(error)", roto.Enc);
        Assert.Equal("no es gzip"u8.ToArray(), roto.Raw);
        Assert.Null(HttpBody.Decode(texto, []).Enc);
    }

    [Fact]
    public void Detect_ReconoceLineasInicialesYBuscaEnMedio()
    {
        Assert.True(HttpDetect.LooksHttpRequest("PROPFIND /x HTTP/1.0\r\n"u8));
        Assert.False(HttpDetect.LooksHttpRequest("GET  HTTP/1.1\r\n"u8));
        Assert.False(HttpDetect.LooksHttpRequest("GET /x HTTP/2.0\r\n"u8));
        Assert.True(HttpDetect.LooksHttpResponse("HTTP/1.1 200\r\n"u8));
        Assert.False(HttpDetect.LooksHttpResponse("HTTP/1.1 20 OK\r\n"u8));
        Assert.Equal(4, HttpDetect.FindResponse("xxx\nHTTP/1.1 404 NF\r\n"u8));
        Assert.Equal(-1, HttpDetect.FindRequest("nada"u8));
    }
}
