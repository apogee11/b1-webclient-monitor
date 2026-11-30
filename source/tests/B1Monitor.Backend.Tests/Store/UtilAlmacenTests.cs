using B1Monitor.Backend.Core.Store;

namespace B1Monitor.Backend.Tests.Store;

/// <summary>Funciones puras del almacén frente a lo que da el Python (valores comprobados con CPython).</summary>
public class UtilAlmacenTests
{
    [Theory]
    [InlineData("/a?access_token=abc&x=1", "/a?access_token=***&x=1")]
    [InlineData("/a?x=1;password=pw#frag", "/a?x=1;password=***#frag")]
    [InlineData("/a?TOKEN=up&Api-Key=k1&api_key=k2&apikey=k3", "/a?TOKEN=***&Api-Key=***&api_key=***&apikey=***")]
    [InlineData("/a?B1SESSION=aa;sid=zz&code=q", "/a?B1SESSION=***&code=***")]
    [InlineData("/a?x=a=b&pwd=1 resto", "/a?x=a=b&pwd=*** resto")]
    [InlineData("/a?mytoken=zz", "/a?mytoken=zz")]          // el nombre debe ser exacto (precede [?&;])
    [InlineData("/sin/query", "/sin/query")]
    public void RedactUrlEnmascaraLosParametrosSensibles(string url, string esperado) =>
        Assert.Equal(esperado, UtilAlmacen.RedactUrl(url));

    [Fact]
    public void RedactUrlRecortaAPuntosDeCodigoConPuntosSuspensivos()
    {
        Assert.Null(UtilAlmacen.RedactUrl(null));
        var emoji = char.ConvertFromUtf32(0x1F642);
        var exacto = new string('b', 399) + emoji;                 // 400 puntos de código (401 unidades UTF-16): intacta
        Assert.Equal(exacto, UtilAlmacen.RedactUrl(exacto));
        var largo = new string('a', 398) + emoji + emoji + emoji;  // 401 puntos: 399 + «…»
        Assert.Equal(new string('a', 398) + emoji + "…", UtilAlmacen.RedactUrl(largo));
        Assert.Equal(new string('a', 399) + "…", UtilAlmacen.RedactUrl(new string('a', 500)));
        // el recorte va DESPUÉS de enmascarar: un valor de token larguísimo no desplaza lo que sigue
        Assert.Equal("/t?token=***&k=1", UtilAlmacen.RedactUrl("/t?token=" + new string('z', 500) + "&k=1"));
    }

    [Theory]
    [InlineData("http", 200L, 2)]
    [InlineData("http", 404L, 4)]
    [InlineData("http", 404.0, 4)]
    [InlineData("http", 599.9, 5)]
    [InlineData("http", "200", 2)]
    [InlineData("http", " 503 ", 5)]
    [InlineData("http", 99L, 0)]
    [InlineData("http", 600L, 0)]
    [InlineData("http", 101L, 0)]
    [InlineData("http", "abc", 0)]
    [InlineData("http", null, 0)]
    [InlineData("http", true, 0)]
    [InlineData("flow", 200L, 0)]
    [InlineData(null, 200L, 0)]
    public void ClsOfClasificaPorElEstado(string? kind, object? status, int esperado) =>
        Assert.Equal(esperado, UtilAlmacen.ClsOf(kind, status));

    [Theory]
    [InlineData(0.0, 0)]
    [InlineData(0.5, 0)]
    [InlineData(1.0, 4)]
    [InlineData(2.0, 8)]
    [InlineData(40.0, 25)]
    [InlineData(1000.0, 43)]
    [InlineData(123456.789, 63)]
    [InlineData(1e12, 63)]
    public void DurBinReparteEn4BinsPorOctava(double dur, int esperado) =>
        Assert.Equal(esperado, UtilAlmacen.DurBin(dur));

    [Fact]
    public void P95ExactoEsElElementoCeilQN()
    {
        Assert.Null(UtilAlmacen.P95Exacto(Array.Empty<double>()));
        Assert.Equal(19.0, UtilAlmacen.P95Exacto(Enumerable.Range(1, 20).Select(i => (double)i).ToList()));
        Assert.Equal(7.0, UtilAlmacen.P95Exacto([7.0]));
    }

    [Fact]
    public void P95DesdeHistogramaInterpolaDentroDelBin()
    {
        Assert.Null(UtilAlmacen.P95DesdeHistograma(new Dictionary<int, long>()));
        var v = UtilAlmacen.P95DesdeHistograma(new Dictionary<int, long> { [8] = 100 })!.Value;
        Assert.InRange(v, 2.0, 2.0 * Math.Pow(2, 0.25));          // el bin 8 cubre [2, 2,378)
    }

    [Theory]
    [InlineData(1799999940.0, 60, 29999999L)]
    [InlineData(1799999999.999, 60, 29999999L)]
    [InlineData(0.0, 3600, 0L)]
    [InlineData(-5.0, 60, -1L)]
    [InlineData(1799999999.0, 3600, 499999L)]
    public void CuboDeEsLaDivisionEnteraDePython(double ts, int res, long esperado) =>
        Assert.Equal(esperado, UtilAlmacen.CuboDe(ts, res));

    [Theory]
    [InlineData(40.0, "40.0")]
    [InlineData(1e-05, "1e-05")]
    [InlineData(0.0001, "0.0001")]
    [InlineData(0.00001234, "1.234e-05")]
    [InlineData(1e16, "1e+16")]
    [InlineData(1e15, "1000000000000000.0")]
    [InlineData(1234567890123456.0, "1234567890123456.0")]
    [InlineData(123456789012345680.0, "1.2345678901234568e+17")]
    [InlineData(5e-324, "5e-324")]
    [InlineData(1.5e300, "1.5e+300")]
    [InlineData(0.1, "0.1")]
    [InlineData(1.0 / 3, "0.3333333333333333")]
    [InlineData(-2.5, "-2.5")]
    [InlineData(0.0, "0.0")]
    [InlineData(123456.789, "123456.789")]
    [InlineData(1799999999.999, "1799999999.999")]
    [InlineData(1e22, "1e+22")]
    [InlineData(100.0, "100.0")]
    public void ReprFloatSigueElReprDePython(double d, string esperado) =>
        Assert.Equal(esperado, JsonPython.ReprFloat(d));

    [Fact]
    public void ElJsonCompactoNoEscapaElNoAsciiYEscapaLosControles()
    {
        var emoji = char.ConvertFromUtf32(0x1F642);
        var v = new List<object?> { "línea\n\t\"q\"\\ \u0001 ñ " + emoji, null, true, 3L, 2.5, new Dictionary<string, object?> { ["k"] = "x/y <z> &" } };
        Assert.Equal("[\"línea\\n\\t\\\"q\\\"\\\\ \\u0001 ñ " + emoji + "\",null,true,3,2.5,{\"k\":\"x/y <z> &\"}]",
            JsonPython.Codificar(v));
    }
}
