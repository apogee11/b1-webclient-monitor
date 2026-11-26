using B1Monitor.Common.Conexion;
using B1Monitor.Common.Enroll;
using B1Monitor.Common.Sistema.Fakes;

namespace B1Monitor.Common.Tests;

public class EnrollTests
{
    private const string Codigo = "ABCD-EFGH-JKMN";

    private static CadenaConexion Cadena(ServidorAltaFalso s, string? huella = null, string codigo = Codigo) =>
        CadenaConexion.Crear("127.0.0.1", s.Puerto, huella ?? s.Huella, codigo);

    private static OpcionesEnroll SinEspera(List<TimeSpan> esperas, int maxReintentos = 3, TimeSpan? maxEspera = null) => new()
    {
        MaxReintentos = maxReintentos,
        MaxEsperaPorReintento = maxEspera ?? TimeSpan.FromSeconds(60),
        Esperar = (t, _) =>
        {
            esperas.Add(t);
            return Task.CompletedTask;
        },
    };

    [Fact]
    public async Task CanjeCorrectoDevuelveElToken()
    {
        await using var s = new ServidorAltaFalso(Codigo);
        using var c = new EnrollClient(Cadena(s));

        var r = await c.CanjearAsync("sap-prod-1", "1.0.0", ["gate", "tcli"]);

        Assert.Equal("sap-prod-1", r.Name);
        Assert.Equal(ServidorAltaFalso.TokenEmitido, r.Token);
        Assert.EndsWith("/api/ingest", r.IngestUrl);
        var p = Assert.Single(s.Peticiones);
        Assert.Equal("/api/enroll", p.Ruta);
        Assert.Contains("\"services\":[\"gate\",\"tcli\"]", p.Cuerpo);
    }

    [Fact]
    public async Task ComprobarNoQuemaElCodigo()
    {
        await using var s = new ServidorAltaFalso(Codigo);
        using var c = new EnrollClient(Cadena(s));

        await c.ComprobarAsync();
        await c.ComprobarAsync();
        var r = await c.CanjearAsync("det", "1.0.0");

        Assert.Equal(ServidorAltaFalso.TokenEmitido, r.Token);
    }

    [Fact]
    public async Task UnCodigoSoloSeCanjeaUnaVez()
    {
        await using var s = new ServidorAltaFalso(Codigo);
        using var c = new EnrollClient(Cadena(s));
        await c.CanjearAsync("uno", "1.0.0");

        var ex = await Assert.ThrowsAsync<EnrollException>(() => c.CanjearAsync("dos", "1.0.0"));

        Assert.Equal(TipoErrorAlta.CodigoInvalido, ex.Tipo);
    }

    [Fact]
    public async Task HuellaDistintaSeRechazaSinEnviarElCodigo()
    {
        await using var s = new ServidorAltaFalso(Codigo);
        var otra = new string('a', 64);
        using var c = new EnrollClient(Cadena(s, otra));

        var ex = await Assert.ThrowsAsync<EnrollException>(() => c.CanjearAsync("det", "1.0.0"));
        var ex2 = await Assert.ThrowsAsync<EnrollException>(() => c.ComprobarAsync());

        Assert.Equal(TipoErrorAlta.HuellaNoCoincide, ex.Tipo);
        Assert.Equal(TipoErrorAlta.HuellaNoCoincide, ex2.Tipo);
        Assert.Empty(s.Peticiones);
        Assert.DoesNotContain(Codigo, ex.ToString());
    }

    [Fact]
    public async Task CodigoInvalidoDa401ConMensajeClaro()
    {
        await using var s = new ServidorAltaFalso(Codigo);
        using var c = new EnrollClient(Cadena(s, codigo: "ZZZZ-ZZZZ-ZZZZ"));

        var ex = await Assert.ThrowsAsync<EnrollException>(() => c.CanjearAsync("det", "1.0.0"));

        Assert.Equal(TipoErrorAlta.CodigoInvalido, ex.Tipo);
        Assert.Contains("expired", ex.Message);
        Assert.DoesNotContain("ZZZZ", ex.Message);
    }

    [Fact]
    public async Task NombreRepetidoDa409ConMensajeClaro()
    {
        await using var s = new ServidorAltaFalso(Codigo);
        using var a = new EnrollClient(Cadena(s));
        await a.CanjearAsync("mismo", "1.0.0");
        s.NuevoCodigo("QQQQ-QQQQ-QQQQ");
        using var b = new EnrollClient(Cadena(s, codigo: "QQQQ-QQQQ-QQQQ"));

        var ex = await Assert.ThrowsAsync<EnrollException>(() => b.CanjearAsync("mismo", "1.0.0"));

        Assert.Equal(TipoErrorAlta.NombreEnUso, ex.Tipo);
        Assert.Contains("name", ex.Message);
    }

    [Fact]
    public async Task Los429SeReintentanRespetandoRetryAfter()
    {
        await using var s = new ServidorAltaFalso(Codigo) { RetryAfterSegundos = 7 };
        s.Rechazar429(2);
        var esperas = new List<TimeSpan>();
        using var c = new EnrollClient(Cadena(s), SinEspera(esperas));

        var r = await c.CanjearAsync("det", "1.0.0");

        Assert.Equal(ServidorAltaFalso.TokenEmitido, r.Token);
        Assert.Equal([TimeSpan.FromSeconds(7), TimeSpan.FromSeconds(7)], esperas);
        Assert.Equal(3, s.Peticiones.Count);
    }

    [Fact]
    public async Task SinReintentosSuficientesDa429ConMensajeClaro()
    {
        await using var s = new ServidorAltaFalso(Codigo) { RetryAfterSegundos = 90 };
        s.Rechazar429(10);
        var esperas = new List<TimeSpan>();
        using var c = new EnrollClient(Cadena(s), SinEspera(esperas, maxReintentos: 2, maxEspera: TimeSpan.FromMinutes(5)));

        var ex = await Assert.ThrowsAsync<EnrollException>(() => c.CanjearAsync("det", "1.0.0"));

        Assert.Equal(TipoErrorAlta.DemasiadosIntentos, ex.Tipo);
        Assert.Equal(TimeSpan.FromSeconds(90), ex.ReintentarEn);
        Assert.Contains("2 min", ex.Message);
        Assert.Equal(2, esperas.Count);
        Assert.Equal(3, s.Peticiones.Count);
    }

    [Fact]
    public async Task UnaEsperaDemasiadoLargaNoSeEspera()
    {
        await using var s = new ServidorAltaFalso(Codigo) { RetryAfterSegundos = 600 };
        s.Rechazar429(1);
        var esperas = new List<TimeSpan>();
        using var c = new EnrollClient(Cadena(s), SinEspera(esperas, maxEspera: TimeSpan.FromSeconds(60)));

        var ex = await Assert.ThrowsAsync<EnrollException>(() => c.ComprobarAsync());

        Assert.Equal(TipoErrorAlta.DemasiadosIntentos, ex.Tipo);
        Assert.Empty(esperas);
        Assert.Contains("10 min", ex.Message);
    }

    [Fact]
    public async Task ServidorApagadoDaSinConexion()
    {
        var s = new ServidorAltaFalso(Codigo);
        var cadena = Cadena(s);
        await s.DisposeAsync();
        using var c = new EnrollClient(cadena);

        var ex = await Assert.ThrowsAsync<EnrollException>(() => c.ComprobarAsync());

        Assert.Equal(TipoErrorAlta.SinConexion, ex.Tipo);
    }

    [Fact]
    public async Task ElTokenSeGuardaRestringidoYNoApareceEnNingunaSalida()
    {
        await using var s = new ServidorAltaFalso(Codigo);
        using var c = new EnrollClient(Cadena(s));
        var r = await c.CanjearAsync("det", "1.0.0");
        var fs = new FakeFileSystem();
        var almacen = new AlmacenToken(fs, @"C:\B1MonitorTest\datos\token.txt");

        almacen.Guardar(r.Token);

        Assert.Contains(almacen.Ruta, fs.Restringidos);
        Assert.Equal(ServidorAltaFalso.TokenEmitido, almacen.Leer());
        Assert.DoesNotContain(ServidorAltaFalso.TokenEmitido, r.ToString());
        Assert.DoesNotContain(ServidorAltaFalso.TokenEmitido, almacen.ToString());
        Assert.DoesNotContain(Codigo, Cadena(s).ToString());
        almacen.Borrar();
        Assert.Null(almacen.Leer());
    }

    [Fact]
    public void GuardarUnTokenVacioFalla() =>
        Assert.Throws<ArgumentException>(() => new AlmacenToken(new FakeFileSystem(), @"C:\x\t.txt").Guardar("  "));
}
