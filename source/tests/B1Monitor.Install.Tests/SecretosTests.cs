using B1Monitor.Common.Enroll;
using B1Monitor.Common.Sistema;
using B1Monitor.Common.Tests;
using B1Monitor.Install.Tests.Support;

namespace B1Monitor.Install.Tests;

/// <summary>Ni el token ni el código de alta aparecen jamás en la salida (texto ni <c>--json</c>) ni en lo que se escribe salvo el fichero del token.</summary>
public class SecretosTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnaInstalacionCompleta_NoFiltraNiTokenNiCodigo(bool json)
    {
        await using var servidor = new ServidorAltaFalso(EscenarioInstalacion.Codigo);
        var e = new EscenarioInstalacion("127.0.0.1", servidor.Puerto, servidor.Huella);
        var extra = json ? new[] { "--json" } : [];

        var codigos = new[]
        {
            await e.Ejecutar("validar", extra),
            await e.Ejecutar("init", extra),
            await e.Ejecutar("probar-backend", extra),
            await e.Ejecutar("alta", extra),
        };
        e.InstalarBinario();
        e.Api.Estado = null;
        var rest = new[]
        {
            await e.Ejecutar("install-service", extra),
            await e.Ejecutar("status", extra),
            await e.Ejecutar("uninstall", [.. extra, "--purge"]),
        };

        Assert.All(codigos, c => Assert.True(c is 0 or 3));
        Assert.All(rest, c => Assert.True(c is 0 or 3));
        Assert.NotEmpty(e.Consola.Salida);
        Assert.DoesNotContain(ServidorAltaFalso.TokenEmitido, e.Consola.Todo);
        Assert.DoesNotContain(EscenarioInstalacion.Codigo, e.Consola.Todo);
    }

    [Fact]
    public async Task TambienEnLosErrores_DeCodigoInvalidoYBackendCaido()
    {
        var servidor = new ServidorAltaFalso("ZZZZ-ZZZZ-ZZZZ");
        var e = new EscenarioInstalacion("127.0.0.1", servidor.Puerto, servidor.Huella);
        await e.Ejecutar("init");
        await e.Ejecutar("alta");
        await servidor.DisposeAsync();
        await e.Ejecutar("alta");
        await e.Ejecutar("probar-backend");

        Assert.DoesNotContain(EscenarioInstalacion.Codigo, e.Consola.Todo);
    }

    [Fact]
    public async Task ElTokenSoloQuedaEnSuFichero_YElConfigNoLoLleva()
    {
        await using var servidor = new ServidorAltaFalso(EscenarioInstalacion.Codigo);
        var e = new EscenarioInstalacion("127.0.0.1", servidor.Puerto, servidor.Huella);
        await e.Ejecutar("init");
        await e.Ejecutar("alta");

        foreach (var ruta in e.Fs.Ficheros.Where(f => f != e.Rutas.Token && f != EscenarioInstalacion.RutaIni))
        {
            Assert.DoesNotContain(ServidorAltaFalso.TokenEmitido, e.Fs.LeerTexto(ruta));
        }
        Assert.Equal(ServidorAltaFalso.TokenEmitido, new AlmacenToken(e.Fs, e.Rutas.Token).Leer());
    }

    [Fact]
    public void ElGestorRealDeServicios_RechazaNombresAjenos_SinLlamarANada()
    {
        var real = new B1Monitor.Common.Sistema.Reales.TareaProgramadaReal();

        Assert.Throws<ArgumentException>(() => real.Estado("B1Gate"));
        Assert.Throws<ArgumentException>(() => real.Eliminar("MSSQLSERVER"));
        Assert.Throws<ArgumentException>(() => real.Instalar(new ServicioSpec("Spooler", "x", @"C:\x.exe", "", "LocalSystem")));
    }
}
