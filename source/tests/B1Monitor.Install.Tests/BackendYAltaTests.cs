using B1Monitor.Common.Enroll;
using B1Monitor.Common.Tests;
using B1Monitor.Install.Tests.Support;

namespace B1Monitor.Install.Tests;

/// <summary><c>probar-backend</c> y <c>alta</c> contra un backend falso en proceso con TLS autofirmado (contrato del ADR 0006).</summary>
public class BackendYAltaTests
{
    private static async Task<(ServidorAltaFalso Servidor, EscenarioInstalacion Escenario)> Preparar(bool exponerVersion = false)
    {
        var servidor = new ServidorAltaFalso(EscenarioInstalacion.Codigo) { ExponerVersion = exponerVersion };
        var e = new EscenarioInstalacion("127.0.0.1", servidor.Puerto, servidor.Huella);
        Assert.Equal(0, await e.Ejecutar("init"));
        e.Consola.Salida.Clear();
        return (servidor, e);
    }

    [Fact]
    public async Task ProbarBackend_CodigoValido_NoLoQuema_YMuestraLaVersion()
    {
        var (servidor, e) = await Preparar(exponerVersion: true);
        await using var _ = servidor;

        Assert.Equal(0, await e.Ejecutar("probar-backend"));
        Assert.Contains("its certificate matches", e.Consola.Todo);
        Assert.Contains("registration key is valid", e.Consola.Todo);
        Assert.Contains("9.9.9-prueba", e.Consola.Todo);
        Assert.DoesNotContain(EscenarioInstalacion.Codigo, e.Consola.Todo);
        Assert.Equal(["/api/enroll/check"], servidor.Peticiones.Select(p => p.Ruta).ToArray());

        // sigue valiendo: un segundo «probar» y después el alta funcionan
        Assert.Equal(0, await e.Ejecutar("probar-backend"));
        Assert.Equal(0, await e.Ejecutar("alta"));
    }

    [Fact]
    public async Task ProbarBackend_SinApiVersion_SeOmiteYSigue()
    {
        var (servidor, e) = await Preparar(exponerVersion: false);
        await using var _ = servidor;

        Assert.Equal(0, await e.Ejecutar("probar-backend"));
        Assert.Contains("does not offer /api/version", e.Consola.Todo);
    }

    [Fact]
    public async Task ProbarBackend_CodigoInvalido_Codigo1_SinRepetirElCodigo()
    {
        var servidor = new ServidorAltaFalso("ZZZZ-ZZZZ-ZZZZ");
        await using var _ = servidor;
        var e = new EscenarioInstalacion("127.0.0.1", servidor.Puerto, servidor.Huella);

        Assert.Equal(1, await e.Ejecutar("probar-backend"));
        Assert.Contains("enrollment code is not valid", e.Consola.Todo);
        Assert.DoesNotContain(EscenarioInstalacion.Codigo, e.Consola.Todo);
    }

    [Fact]
    public async Task ProbarBackend_BackendInaccesible_Codigo2()
    {
        var servidor = new ServidorAltaFalso(EscenarioInstalacion.Codigo);
        var e = new EscenarioInstalacion("127.0.0.1", servidor.Puerto, servidor.Huella);
        await servidor.DisposeAsync();

        Assert.Equal(2, await e.Ejecutar("probar-backend"));
        Assert.Contains("Could not connect", e.Consola.Todo);
    }

    [Fact]
    public async Task ProbarBackend_HuellaDistinta_Codigo2_SinEnviarElCodigo()
    {
        var servidor = new ServidorAltaFalso(EscenarioInstalacion.Codigo);
        await using var _ = servidor;
        var e = new EscenarioInstalacion("127.0.0.1", servidor.Puerto, new string('b', 64));

        Assert.Equal(2, await e.Ejecutar("probar-backend"));
        Assert.Contains("does not match the fingerprint", e.Consola.Todo);
        Assert.Empty(servidor.Peticiones);
    }

    [Fact]
    public async Task ProbarBackend_FormatoDeHuellaOCodigoMalo_Codigo1_SinConectar()
    {
        var servidor = new ServidorAltaFalso(EscenarioInstalacion.Codigo);
        await using var _ = servidor;
        var e = new EscenarioInstalacion("127.0.0.1", servidor.Puerto, servidor.Huella);
        e.R.BackendCodigo = "corto";
        e.Guardar();

        Assert.Equal(1, await e.Ejecutar("probar-backend"));
        Assert.Empty(servidor.Peticiones);
    }

    [Fact]
    public async Task ProbarBackend_ModoManual_HuellaYTokenPorEntrada_HaceFaltaElToken()
    {
        var servidor = new ServidorAltaFalso(EscenarioInstalacion.Codigo);
        await using var _ = servidor;
        var e = new EscenarioInstalacion("127.0.0.1", servidor.Puerto, servidor.Huella);
        e.R.BackendModo = "manual";
        e.R.BackendCodigo = "";
        e.Guardar();

        Assert.Equal(1, await e.Ejecutar("probar-backend"));
        Assert.Contains("No token", e.Consola.Todo);
    }

    [Fact]
    public async Task Alta_CanjeaElCodigo_GuardaElTokenConAcl_YNoLoImprime()
    {
        var (servidor, e) = await Preparar();
        await using var _ = servidor;

        Assert.Equal(0, await e.Ejecutar("alta", "--json"));

        Assert.Equal(ServidorAltaFalso.TokenEmitido, new AlmacenToken(e.Fs, e.Rutas.Token).Leer());
        Assert.Contains(e.Rutas.Token, e.Fs.Restringidos);
        Assert.DoesNotContain(ServidorAltaFalso.TokenEmitido, e.Consola.Todo);
        Assert.DoesNotContain(EscenarioInstalacion.Codigo, e.Consola.Todo);
        Assert.DoesNotContain(ServidorAltaFalso.TokenEmitido, e.Fs.LeerTexto(e.Rutas.Config));
        var canje = servidor.Peticiones.Single(p => p.Ruta == "/api/enroll");
        Assert.Contains("\"name\":\"det-sap-1\"", canje.Cuerpo);
        Assert.Contains("\"version\":\"1.2.3-prueba\"", canje.Cuerpo);
        Assert.Contains("servicelayer", canje.Cuerpo);
    }

    [Fact]
    public async Task Alta_CodigoYaUsado_Codigo1_SinToken()
    {
        var (servidor, e) = await Preparar();
        await using var _ = servidor;
        Assert.Equal(0, await e.Ejecutar("alta"));
        new AlmacenToken(e.Fs, e.Rutas.Token).Borrar();

        Assert.Equal(1, await e.Ejecutar("alta"));
        Assert.Contains("enrollment code is not valid", e.Consola.Todo);
        Assert.False(e.Fs.ExisteFichero(e.Rutas.Token));
    }

    [Fact]
    public async Task Alta_ConTokenYaGuardado_NoGastaOtroCodigo_SalvoForzar()
    {
        var (servidor, e) = await Preparar();
        await using var _ = servidor;
        Assert.Equal(0, await e.Ejecutar("alta"));
        servidor.NuevoCodigo(EscenarioInstalacion.Codigo);
        var antes = servidor.Peticiones.Count;

        Assert.Equal(3, await e.Ejecutar("alta"));
        Assert.Equal(antes, servidor.Peticiones.Count);

        e.R.Nombre = "det-sap-2";
        e.Guardar();
        Assert.Equal(0, await e.Ejecutar("alta", "--forzar"));
        Assert.Equal(antes + 1, servidor.Peticiones.Count);
    }

    [Fact]
    public async Task Alta_NombreEnUso_409_Codigo1()
    {
        var (servidor, e) = await Preparar();
        await using var _ = servidor;
        Assert.Equal(0, await e.Ejecutar("alta"));
        servidor.NuevoCodigo(EscenarioInstalacion.Codigo);

        Assert.Equal(1, await e.Ejecutar("alta", "--forzar"));
        Assert.Contains("A detector with that name already exists", e.Consola.Todo);
    }

    [Fact]
    public async Task Alta_DemasiadosIntentos_429_Codigo2_ConElTiempoDeEspera()
    {
        var (servidor, e) = await Preparar();
        await using var _ = servidor;
        servidor.Rechazar429(10);
        servidor.RetryAfterSegundos = 120;

        Assert.Equal(2, await e.Ejecutar("alta"));
        Assert.Contains("temporarily blocked", e.Consola.Todo);
        Assert.Contains("2 min", e.Consola.Todo);
        Assert.False(e.Fs.ExisteFichero(e.Rutas.Token));
    }

    [Fact]
    public async Task Alta_429ConEsperaCorta_ReintentaYTermina()
    {
        var (servidor, e) = await Preparar();
        await using var _ = servidor;
        servidor.Rechazar429(1);
        servidor.RetryAfterSegundos = 1;

        Assert.Equal(0, await e.Ejecutar("alta"));
        Assert.True(e.Fs.ExisteFichero(e.Rutas.Token));
    }

    [Fact]
    public async Task Alta_BackendInaccesible_Codigo2()
    {
        var (servidor, e) = await Preparar();
        await servidor.DisposeAsync();

        Assert.Equal(2, await e.Ejecutar("alta"));
        Assert.False(e.Fs.ExisteFichero(e.Rutas.Token));
    }

    [Fact]
    public async Task Alta_SinInit_PideHacerloAntes()
    {
        var servidor = new ServidorAltaFalso(EscenarioInstalacion.Codigo);
        await using var _ = servidor;
        var e = new EscenarioInstalacion("127.0.0.1", servidor.Puerto, servidor.Huella);

        Assert.Equal(1, await e.Ejecutar("alta"));
        Assert.Empty(servidor.Peticiones);
    }

    [Fact]
    public async Task Alta_ModoManual_GuardaElTokenQueLlegaPorLaEntrada_YNoLoImprime()
    {
        var e = new EscenarioInstalacion();
        e.R.BackendModo = "manual";
        e.R.BackendCodigo = "";
        e.Guardar();
        Assert.Equal(0, await e.Ejecutar("init"));
        e.EntradaEstandar = "  test-token-0001  ";

        Assert.Equal(0, await e.Ejecutar("alta", "--token-stdin"));

        Assert.Equal("test-token-0001", new AlmacenToken(e.Fs, e.Rutas.Token).Leer());
        Assert.Contains(e.Rutas.Token, e.Fs.Restringidos);
        Assert.DoesNotContain("test-token-0001", e.Consola.Todo);
    }

    [Fact]
    public async Task Alta_ModoManual_SinToken_Codigo1()
    {
        var e = new EscenarioInstalacion();
        e.R.BackendModo = "manual";
        e.R.BackendCodigo = "";
        e.Guardar();
        await e.Ejecutar("init");

        Assert.Equal(1, await e.Ejecutar("alta"));
        Assert.Equal(1, await e.Ejecutar("alta", "--token-stdin"));
        Assert.False(e.Fs.ExisteFichero(e.Rutas.Token));
    }

    [Fact]
    public async Task Alta_SiElTokenNoSePuedeEscribir_FallaANTESdeGastarElCodigo()
    {
        var (servidor, e) = await Preparar();
        await using var _ = servidor;
        e.Fs.FallaEscritura = (ruta, _) => ruta == e.Rutas.Token;

        Assert.Equal(2, await e.Ejecutar("alta"));

        Assert.Empty(servidor.Peticiones);
        Assert.Contains("Fix the permission or path", e.Consola.Todo);

        // al arreglar el disco el mismo código sigue valiendo
        e.Fs.FallaEscritura = null;
        Assert.Equal(0, await e.Ejecutar("alta"));
    }

    [Fact]
    public async Task Alta_SiGuardarFallaTrasCanjear_ExplicaQueHacerSinImprimirElToken()
    {
        var (servidor, e) = await Preparar();
        await using var _ = servidor;
        e.Fs.FallaEscritura = (ruta, contenido) => ruta == e.Rutas.Token && contenido.Length > 0;

        Assert.Equal(2, await e.Ejecutar("alta"));

        Assert.Contains("token could not be saved", e.Consola.Todo);
        Assert.Contains("then install again", e.Consola.Todo);
        Assert.Contains("Revoke", e.Consola.Todo);
        Assert.Contains("det-sap-1", e.Consola.Todo);
        Assert.DoesNotContain(ServidorAltaFalso.TokenEmitido, e.Consola.Todo);
        Assert.DoesNotContain(EscenarioInstalacion.Codigo, e.Consola.Todo);
        Assert.False(e.Fs.ExisteFichero(e.Rutas.Token));
    }

    [Fact]
    public async Task Alta_ConForzar_SiElCanjeFalla_ConservaElTokenAnterior()
    {
        var (servidor, e) = await Preparar();
        await using var _ = servidor;
        Assert.Equal(0, await e.Ejecutar("alta"));
        e.R.BackendCodigo = "ZZZZ-ZZZZ-ZZZZ";
        e.Guardar();

        Assert.Equal(1, await e.Ejecutar("alta", "--forzar"));

        Assert.Equal(ServidorAltaFalso.TokenEmitido, new AlmacenToken(e.Fs, e.Rutas.Token).Leer());
    }

    [Fact]
    public async Task Alta_SiElBackendRegistraOtroNombre_ElConfigUsaElSuyo_YAvisa()
    {
        var (servidor, e) = await Preparar();
        await using var _ = servidor;
        servidor.NombreDevuelto = "det-sap-1-normalizado";

        Assert.Equal(3, await e.Ejecutar("alta"));

        Assert.Equal("det-sap-1-normalizado", e.ConfigEscrita().GetProperty("name").GetString());
        Assert.Contains("registered this detector as 'det-sap-1-normalizado'", e.Consola.Todo);
    }

    [Fact]
    public async Task Alta_SiElBackendIndicaOtraDireccionDeEnvio_AvisaYNoLaAplica()
    {
        var (servidor, e) = await Preparar();
        await using var _ = servidor;
        var antes = e.ConfigEscrita().GetProperty("push").GetProperty("backend_url").GetString();
        servidor.IngestUrlDevuelta = "https://otro-host:9999/api/ingest";

        Assert.Equal(3, await e.Ejecutar("alta"));

        Assert.Contains("reports another address", e.Consola.Todo);
        Assert.Equal(antes, e.ConfigEscrita().GetProperty("push").GetProperty("backend_url").GetString());
    }
}
