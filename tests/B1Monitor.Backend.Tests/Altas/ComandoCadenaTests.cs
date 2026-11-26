using System.Text.Json;
using B1Monitor.Backend.Core.Comandos;
using B1Monitor.Backend.Core.Enrollment;
using B1Monitor.Backend.Core.Tls;
using B1Monitor.Common.Conexion;

namespace B1Monitor.Backend.Tests.Altas;

/// <summary>B12: subcomando <c>cadena</c> (código de alta + huella + host:puerto en una sola cadena).</summary>
public sealed class ComandoCadenaTests : IDisposable
{
    private readonly string _carpeta = Path.Combine(Path.GetTempPath(), "b1m_cad_" + Guid.NewGuid().ToString("N")[..10]);

    public ComandoCadenaTests() => Directory.CreateDirectory(_carpeta);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_carpeta, true);
        }
        catch (IOException)
        {
            // temporal
        }
    }

    private string Config(string extra = "") =>
        Escribir($$"""{"data_dir":"{{_carpeta.Replace('\\', '/')}}/datos","listen_port":18444,"public_host":"srv-prueba"{{extra}}}""");

    private string Escribir(string json)
    {
        var ruta = Path.Combine(_carpeta, "config.json");
        File.WriteAllText(ruta, json);
        return ruta;
    }

    private (int Codigo, string Salida, string Error) Ejecutar(params string[] args)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        var c = ComandoCadena.Ejecutar(args, _carpeta, o, e);
        return (c, o.ToString().Trim(), e.ToString());
    }

    [Fact]
    public void GeneraUnaCadenaValidaConLaHuellaDelCertificadoYUnCodigoDeUnSoloUso()
    {
        var cfg = Config();
        var (codigo, salida, _) = Ejecutar("--config", cfg, "--etiqueta", "sap-prod", "--ttl", "2h");
        Assert.Equal(0, codigo);
        var cadena = CadenaConexion.Analizar(salida);
        Assert.Equal("srv-prueba", cadena.Host);
        Assert.Equal(18444, cadena.Puerto);
        var estado = new CertService().Estado(Path.Combine(_carpeta, "datos", "tls"));
        Assert.Equal(estado.Huella, cadena.Huella);

        using var altas = new EnrollmentStore(Path.Combine(_carpeta, "datos", "monitor.sqlite"));
        Assert.True(altas.CodigoValido(cadena.Codigo));
        Assert.Equal(ResultadoCanje.Correcto, altas.Canjear(cadena.Codigo, "d", "1", null).Resultado);
        Assert.False(altas.CodigoValido(cadena.Codigo));

        // la huella es estable entre ejecuciones y cada ejecución da un código nuevo
        var segunda = CadenaConexion.Analizar(Ejecutar("--config", cfg).Salida);
        Assert.Equal(cadena.Huella, segunda.Huella);
        Assert.NotEqual(cadena.Codigo, segunda.Codigo);
    }

    [Fact]
    public void LaSalidaJsonLlevaLaCadenaYLaCaducidad()
    {
        var (codigo, salida, _) = Ejecutar("--config", Config(), "--json", "--host", "otro.ejemplo");
        Assert.Equal(0, codigo);
        var j = JsonDocument.Parse(salida).RootElement;
        Assert.Equal("cadena", j.GetProperty("paso").GetString());
        Assert.Equal("ok", j.GetProperty("estado").GetString());
        Assert.Equal("otro.ejemplo", CadenaConexion.Analizar(j.GetProperty("cadena").GetString()).Host);
        Assert.True(j.GetProperty("expira").GetDouble() > DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        Assert.DoesNotContain(CadenaConexion.Analizar(j.GetProperty("cadena").GetString()).Codigo, j.GetProperty("mensaje").GetString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--ttl", "5m")]
    [InlineData("--ttl", "8d")]
    [InlineData("--ttl", "x")]
    public void UnaCaducidadFueraDeRangoOMalEscritaSeRechaza(string a, string b)
    {
        var (codigo, salida, error) = Ejecutar("--config", Config(), a, b);
        Assert.NotEqual(0, codigo);
        Assert.Equal("", salida);
        Assert.NotEqual("", error);
    }

    [Fact]
    public void SinTlsNoHayHuellaQuePonerYArgumentosDesconocidosSeRechazan()
    {
        Assert.Equal(1, Ejecutar("--config", Config(""","tls":{"enabled":false}""")).Codigo);
        Assert.Equal(1, Ejecutar("--config", Config(), "--nada").Codigo);
        Assert.Equal(2, Ejecutar("--config", Path.Combine(_carpeta, "no-existe.json")).Codigo);
    }

    [Theory]
    [InlineData("24h", 86400)]
    [InlineData("90m", 5400)]
    [InlineData("7d", 604800)]
    [InlineData("3600", 3600)]
    public void AnalizaLasCaducidades(string texto, double segundos) =>
        Assert.Equal(segundos, ComandoCadena.AnalizarTtl(texto)!.Value.TotalSeconds);

    [Fact]
    public void ConClaveStdinRegistraLaClaveCompartidaYLaCadenaLaLleva_SinCaducidadNiGastarse()
    {
        var cfg = Config();
        var o = new StringWriter();
        var e = new StringWriter();
        var codigo = ComandoCadena.Ejecutar(["--config", cfg, "--clave-stdin", "--json"], _carpeta, o, e, new StringReader("﻿se1d-0rb1-m0n1\n"));
        Assert.Equal(0, codigo);
        var j = JsonDocument.Parse(o.ToString().Trim()).RootElement;
        var cadena = CadenaConexion.Analizar(j.GetProperty("cadena").GetString());
        Assert.Equal("SE1D-0RB1-M0N1", cadena.Codigo);
        Assert.Equal(EnrollmentStore.SinCaducidad, j.GetProperty("expira").GetDouble());
        Assert.DoesNotContain("SE1D", j.GetProperty("mensaje").GetString(), StringComparison.Ordinal);

        using var altas = new EnrollmentStore(Path.Combine(_carpeta, "datos", "monitor.sqlite"));
        Assert.Equal(ResultadoCanje.Correcto, altas.Canjear("SE1D-0RB1-M0N1", "d", "1", null).Resultado);
        Assert.Equal(ResultadoCanje.Correcto, altas.Canjear("SE1D-0RB1-M0N1", "d", "1", null).Resultado);   // reutilizable
        Assert.True(altas.CodigoValido("SE1D-0RB1-M0N1"));

        // repetir la instalación con la misma clave no cambia nada
        var otra = ComandoCadena.Ejecutar(["--config", cfg, "--clave-stdin"], _carpeta, new StringWriter(), new StringWriter(), new StringReader("SE1D-0RB1-M0N1"));
        Assert.Equal(0, otra);
    }

    [Fact]
    public void ConClaveStdinInvalidaSeRechazaSinEscribirNada()
    {
        var e = new StringWriter();
        var codigo = ComandoCadena.Ejecutar(["--config", Config(), "--clave-stdin"], _carpeta, new StringWriter(), e, new StringReader("clave-mala"));
        Assert.Equal(1, codigo);
        Assert.Contains("XXXX-XXXX-XXXX", e.ToString());
    }
}
