using System.Text.Json;
using B1Monitor.Common.Conexion;
using B1Monitor.Common.Enroll;
using B1Monitor.Install.Tests.Support;

namespace B1Monitor.Install.Tests;

/// <summary>Lo que el script del detector (C3) pide al exe: tamaños, negativa si ya hay instalación, carpetas, datos conservados y análisis de la cadena.</summary>
public class InstalacionDetectorServicesTests
{
    private static string Cadena(string codigo = EscenarioInstalacion.Codigo) =>
        CadenaConexion.Crear("srv-monitor", 18999, new string('b', 64), codigo).Generar();

    [Theory]
    [InlineData("validar")]
    [InlineData("init")]
    public async Task ConServicioYaInstalado_SeNiega_YRemiteAlScriptDeDesinstalar(string comando)
    {
        var e = new EscenarioInstalacion();
        Assert.Equal(0, await e.Ejecutar("init"));
        e.InstalarBinario();
        new AlmacenToken(e.Fs, e.Rutas.Token).Guardar("test-token-0001");
        Assert.Equal(0, await e.Ejecutar("install-service"));
        e.Consola.Salida.Clear();
        e.Consola.Errores.Clear();

        Assert.Equal(1, await e.Ejecutar(comando));        Assert.Contains(e.Consola.Errores, l => l.Contains("[error]") && l.Contains("instalacion") && l.Contains("seidor-sbo-webclient-monitor-services-uninstall.ps1"));
    }

    [Theory]
    [InlineData("validar")]
    [InlineData("init")]
    public async Task CarpetaDeDatosSinEscritura_Bloquea(string comando)
    {
        var e = new EscenarioInstalacion();
        e.Fs.SinEscritura.Add(e.R.RutaDatos);
        Assert.Equal(1, await e.Ejecutar(comando));
        Assert.Contains(e.Consola.Errores, l => l.Contains("[error]") && l.Contains("ruta_datos"));
        Assert.False(e.Fs.ExisteFichero(e.Rutas.Config));
    }

    [Fact]
    public async Task Validar_ConDatosConservados_Avisa_Codigo3()
    {
        var e = new EscenarioInstalacion();
        new AlmacenToken(e.Fs, e.Rutas.Token).Guardar("test-token-0001");
        Assert.Equal(3, await e.Ejecutar("validar"));
        Assert.Contains(e.Consola.Salida, l => l.Contains("[aviso]") && l.Contains("datos") && l.Contains("reused"));
    }

    [Fact]
    public async Task Reinstalar_TrasDesinstalarConservandoDatos_VuelveAValidar_ConAvisoDeDatos()
    {
        var e = new EscenarioInstalacion();
        Assert.Equal(0, await e.Ejecutar("init"));
        e.InstalarBinario();
        new AlmacenToken(e.Fs, e.Rutas.Token).Guardar("test-token-0001");
        Assert.Equal(0, await e.Ejecutar("install-service"));
        Assert.Equal(0, await e.Ejecutar("uninstall"));
        e.Consola.Salida.Clear();

        Assert.Equal(3, await e.Ejecutar("validar"));
        Assert.DoesNotContain(e.Consola.Errores, l => l.Contains("[error]"));
    }

    [Fact]
    public async Task AnalizarCadena_Valida_DevuelveLosCampos_ConJson()
    {
        var e = new EscenarioInstalacion { EntradaEstandar = Cadena() };
        Assert.Equal(0, await e.Comandos().EjecutarAsync(["analizar-cadena", "--cadena-stdin", "--json"]));
        var linea = Assert.Single(e.Consola.Salida);
        var j = JsonDocument.Parse(linea).RootElement;
        Assert.Equal("cadena", j.GetProperty("paso").GetString());
        Assert.Equal("ok", j.GetProperty("estado").GetString());
        Assert.Equal("srv-monitor", j.GetProperty("host").GetString());
        Assert.Equal("18999", j.GetProperty("puerto").GetString());
        Assert.Equal(new string('b', 64), j.GetProperty("huella").GetString());
        Assert.Equal(EscenarioInstalacion.Codigo, j.GetProperty("codigo").GetString());
    }

    [Fact]
    public async Task AnalizarCadena_SinJson_NoImprimeElCodigo()
    {
        var e = new EscenarioInstalacion { EntradaEstandar = Cadena() };
        Assert.Equal(0, await e.Comandos().EjecutarAsync(["analizar-cadena", "--cadena-stdin"]));
        Assert.DoesNotContain(e.Consola.Salida.Concat(e.Consola.Errores), l => l.Contains(EscenarioInstalacion.Codigo));
    }

    [Theory]
    [InlineData("hola")]
    [InlineData("")]
    [InlineData("b1monitor://srv:8899?v=1&fp=abc&code=AB12-CD34-EF56")]
    public async Task AnalizarCadena_Invalida_Devuelve1_SinFiltrarElCodigo(string texto)
    {
        var e = new EscenarioInstalacion { EntradaEstandar = texto };
        Assert.Equal(1, await e.Comandos().EjecutarAsync(["analizar-cadena", "--cadena-stdin", "--json"]));
        var j = JsonDocument.Parse(Assert.Single(e.Consola.Salida)).RootElement;
        Assert.Equal("error", j.GetProperty("estado").GetString());
        Assert.False(j.TryGetProperty("codigo", out _));
        Assert.DoesNotContain(EscenarioInstalacion.Codigo, e.Consola.Salida.Single());
    }

    [Fact]
    public async Task AnalizarCadena_SinCadenaStdin_Devuelve1()
    {
        var e = new EscenarioInstalacion { EntradaEstandar = Cadena() };
        Assert.Equal(1, await e.Comandos().EjecutarAsync(["analizar-cadena"]));
    }
}
