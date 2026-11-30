using System.Text.Json;
using B1Monitor.Common.Configuracion;
using B1Monitor.Common.Conexion;
using B1Monitor.Common.Salida;
using B1Monitor.Common.Sistema.Fakes;
using B1Monitor.Common.Validacion;

namespace B1Monitor.Common.Tests;

public class CadenaConexionTests
{
    private const string Fp = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string Valida = "b1monitor://srv-central:8899?v=1&fp=" + Fp + "&code=AB12-CD34-EF56";

    [Fact]
    public void CadenaValidaSeAnalizaYVuelveAGenerarseIgual()
    {
        var c = CadenaConexion.Analizar(Valida);
        Assert.Equal("srv-central", c.Host);
        Assert.Equal(8899, c.Puerto);
        Assert.Equal(Fp, c.Huella);
        Assert.Equal("AB12-CD34-EF56", c.Codigo);
        Assert.Equal(Valida, c.Generar());
        Assert.Equal("https://srv-central:8899", c.UrlBase);
    }

    [Fact]
    public void LaHuellaSeNormalizaAMinusculasSinSeparadores()
    {
        var conDosPuntos = string.Join(':', Enumerable.Range(0, 32).Select(i => Fp.Substring(i * 2, 2).ToUpperInvariant()));
        var c = CadenaConexion.Analizar($"b1monitor://h:1?v=1&fp={Uri.EscapeDataString(conDosPuntos)}&code=ab12-cd34-ef56");
        Assert.Equal(Fp, c.Huella);
        Assert.Equal("AB12-CD34-EF56", c.Codigo);
    }

    [Fact]
    public void Ipv6VaEntreCorchetes()
    {
        var c = CadenaConexion.Analizar("b1monitor://[fe80::1]:8899?v=1&fp=" + Fp + "&code=AB12-CD34-EF56");
        Assert.Equal("fe80::1", c.Host);
        Assert.StartsWith("b1monitor://[fe80::1]:8899?", c.Generar());
    }

    [Fact]
    public void HuellaCortaDaUnErrorClaro()
    {
        var ex = Assert.Throws<CadenaConexionInvalidaException>(() =>
            CadenaConexion.Analizar("b1monitor://h:1?v=1&fp=abcd&code=AB12-CD34-EF56"));
        Assert.Contains("64 hexadecimal characters (it has 4)", ex.Message);
    }

    [Theory]
    [InlineData("", "empty")]
    [InlineData("https://h:1?v=1", "must start with")]
    [InlineData("b1monitor://h:1", "missing parameters")]
    [InlineData("b1monitor://h?v=1&fp=x&code=y", "The port is missing")]
    [InlineData("b1monitor://h:70000?v=1&fp=x&code=y", "port")]
    [InlineData("b1monitor://h:1?fp=x&code=y", "version (v) is missing")]
    [InlineData("b1monitor://h:1?v=2&fp=x&code=y", "Unsupported")]
    [InlineData("b1monitor://h:1?v=1&code=AB12-CD34-EF56", "fingerprint (fp) is missing")]
    [InlineData("b1monitor://h:1?v=1&fp=" + Fp, "enrollment code (code) is missing")]
    [InlineData("b1monitor://h:1?v=1&fp=" + Fp + "&code=ZZZ", "XXXX-XXXX-XXXX")]
    [InlineData("b1monitor://h:1?v=1&v=1&fp=" + Fp + "&code=AB12-CD34-EF56", "repeated")]
    public void CadenasInvalidasSeRechazanSinFiltrarElCodigo(string texto, string fragmento)
    {
        Assert.False(CadenaConexion.TryAnalizar(texto, out var c, out var error));
        Assert.Null(c);
        Assert.Contains(fragmento, error);
        Assert.DoesNotContain("AB12", error);
    }

    [Fact]
    public void ToStringEnmascaraElCodigo()
    {
        var c = CadenaConexion.Analizar(Valida);
        Assert.DoesNotContain("AB12-CD34-EF56", c.ToString());
        Assert.DoesNotContain("AB12", $"{c}");
    }
}

public class ValidadoresTests
{
    [Theory]
    [InlineData("1", true)]
    [InlineData("65535", true)]
    [InlineData("0", false)]
    [InlineData("65536", false)]
    [InlineData("abc", false)]
    [InlineData("", false)]
    [InlineData("-5", false)]
    public void Puerto1a65535(string texto, bool valido) =>
        Assert.Equal(valido, Validadores.ValidarPuerto("p", texto).Nivel == NivelValidacion.Ok);

    [Fact]
    public void ListaDeDiezNodosCuentaDiez()
    {
        var r = Validadores.ValidarListaPuertos("nodos", "50001, 50002,50003,50004,50005,50006,50007,50008,50009,50010");
        Assert.False(r.TieneErrores);
        Assert.Equal("10 nodes", r.Recuento);
        Assert.Equal("10 nodes", r.Hallazgos.Single().Mensaje);
        Assert.Equal("1 node", Validadores.ValidarListaPuertos("n", "50001").Recuento);
    }

    [Fact]
    public void LosRangosSeRechazanConElTextoExacto()
    {
        var r = Validadores.ValidarListaPuertos("nodos", "50001-50010");
        Assert.True(r.TieneErrores);
        Assert.Equal("No ranges: type each port, separated by commas", r.Hallazgos.Single().Mensaje);
        Assert.Empty(r.Puertos);
    }

    [Theory]
    [InlineData("")]
    [InlineData("50001,,50002")]
    [InlineData("50001,abc")]
    [InlineData("50001,70000")]
    [InlineData("50001,50001")]
    public void ListasMalFormadasSeRechazan(string texto) =>
        Assert.True(Validadores.ValidarListaPuertos("nodos", texto).TieneErrores);

    [Fact]
    public void DuplicadosEntreServiciosYNodosBloquean()
    {
        var h = Validadores.ValidarDuplicados([("gate", 4433), ("el nodo 4433", 4433), ("tcli", 9902)]);
        var e = Assert.Single(h);
        Assert.Equal(NivelValidacion.Error, e.Nivel);
        Assert.Contains("4433", e.Mensaje);
    }

    [Fact]
    public void PuertoSinEscuchaSoloAvisa()
    {
        var h = Validadores.ComprobarEscucha("servicios.tcli", 9902, new FakePortProbe());
        Assert.Equal(NivelValidacion.Aviso, h.Nivel);
        Assert.Equal(NivelValidacion.Ok, Validadores.ComprobarEscucha("servicios.tcli", 9902, new FakePortProbe(9902)).Nivel);
    }

    [Fact]
    public void LaSondaLocalNoFallaConUnPuertoSinUso() =>
        Assert.False(new PortProbeLocal().Escucha(1));
}

public class ValidadorRespuestasTests
{
    private const string Fp = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private static Respuestas Detector()
    {
        var r = new Respuestas
        {
            Rol = Respuestas.Detector,
            Nombre = "srv-sap",
            NombreServicio = "TestSeidorB1MonitorDetector",
            RutaInstalacion = @"C:\B1MonitorTest\Detector",
            RutaDatos = @"C:\B1MonitorTest\datos",
            RutaLogs = @"C:\B1MonitorTest\datos\logs",
            ApiPuerto = "18901",
            StoreMaxEvents = "15000",
            NodosSl = "50001,50002",
        };
        r.UsarCadena(CadenaConexion.Crear("backend", 18899, Fp, "AB12-CD34-EF56"));
        r.Servicios["gate"] = "4433";
        r.Servicios["servicelayer"] = "50000";
        return r;
    }

    private static readonly FakePortProbe TodoEscucha = new(4433, 50000, 50001, 50002);

    [Fact]
    public void RespuestasCorrectasDanCero()
    {
        var h = ValidadorRespuestas.Validar(Detector(), TodoEscucha);
        Assert.Equal(CodigoSalida.Correcto, ValidadorRespuestas.Codigo(h));
        Assert.DoesNotContain(h, x => x.Nivel != NivelValidacion.Ok);
    }

    [Fact]
    public void UnPuertoRepetidoEntreServicioYNodoBloquea()
    {
        var r = Detector();
        r.NodosSl = "50000,50001";
        var h = ValidadorRespuestas.Validar(r, TodoEscucha);
        Assert.Equal(CodigoSalida.ErrorValidacion, ValidadorRespuestas.Codigo(h));
        Assert.Contains(h, x => x.Nivel == NivelValidacion.Error && x.Mensaje.Contains("50000"));
    }

    [Fact]
    public void UnRangoDeNodosBloquea()
    {
        var r = Detector();
        r.NodosSl = "50001-50010";
        var h = ValidadorRespuestas.Validar(r, TodoEscucha);
        Assert.Equal(CodigoSalida.ErrorValidacion, ValidadorRespuestas.Codigo(h));
        Assert.Contains(h, x => x.Mensaje == Validadores.TextoSinRangos);
    }

    [Fact]
    public void UnPuertoSinEscuchaSoloAvisa()
    {
        var h = ValidadorRespuestas.Validar(Detector(), new FakePortProbe(4433, 50000, 50001));
        Assert.Equal(CodigoSalida.CorrectoConAvisos, ValidadorRespuestas.Codigo(h));
        var aviso = Assert.Single(h, x => x.Nivel == NivelValidacion.Aviso);
        Assert.Contains("50002", aviso.Mensaje);
    }

    [Fact]
    public void HuellaYCodigoInvalidosBloqueanSinRepetirElCodigo()
    {
        var r = Detector();
        r.BackendHuella = "abcd";
        r.BackendCodigo = "SECRETO-MAL";
        var h = ValidadorRespuestas.Validar(r, TodoEscucha);
        Assert.Contains(h, x => x.Campo == "backend.huella" && x.Nivel == NivelValidacion.Error);
        Assert.Contains(h, x => x.Campo == "backend.codigo" && x.Nivel == NivelValidacion.Error);
        Assert.DoesNotContain(h, x => x.Mensaje.Contains("SECRETO"));
    }

    [Fact]
    public void RolDesconocidoYBackendSeValidan()
    {
        Assert.Equal(CodigoSalida.ErrorValidacion, ValidadorRespuestas.Codigo(ValidadorRespuestas.Validar(new Respuestas(), TodoEscucha)));
        var b = new Respuestas
        {
            Rol = Respuestas.Backend,
            NombreServicio = "TestSeidorB1MonitorBackend",
            RutaInstalacion = @"C:\B1MonitorTest\Backend\Instalacion",
            RutaDatos = @"C:\B1MonitorTest\Backend\Datos",
            RutaLogs = @"C:\B1MonitorTest\Backend\Datos\logs",
            ServidorPuerto = "18899",
            ServidorCertificado = Respuestas.AutoFirmado,
            ServidorRetencionDias = "7",
        };
        Assert.Equal(CodigoSalida.Correcto, ValidadorRespuestas.Codigo(ValidadorRespuestas.Validar(b, TodoEscucha)));
        b.ServidorCertificado = Respuestas.Pfx;
        Assert.Contains(ValidadorRespuestas.Validar(b, TodoEscucha), x => x.Campo == "servidor.ruta_pfx");
    }
}

public class RespuestasIniTests
{
    [Fact]
    public void IdaYVueltaConservaTodosLosCampos()
    {
        var r = new Respuestas
        {
            Rol = Respuestas.Detector,
            Nombre = "srv",
            NombreServicio = "S",
            RutaInstalacion = @"C:\Program Files\Seidor\Detector",
            RutaDatos = @"C:\ProgramData\x",
            RutaLogs = @"C:\ProgramData\x\logs",
            ApiPuerto = "8901",
            RutaLogsWebClient = @"C:\logs",
            StoreMaxEvents = "15000",
            BackendHost = "b",
            BackendPuerto = "8899",
            BackendHuella = new string('a', 64),
            BackendCodigo = "AB12-CD34-EF56",
            ServidorPuerto = "8899",
            ServidorCertificado = Respuestas.Pfx,
            ServidorRutaPfx = @"C:\c.pfx",
            ServidorRetencionDias = "7",
            NodosSl = "50001,50002",
        };
        r.Servicios["gate"] = "4433";
        r.Servicios["jobservice"] = "40004";
        var copia = Respuestas.Leer(r.Escribir());
        Assert.Equal(r.Escribir(), copia.Escribir());
        Assert.Equal("4433", copia.Servicios["GATE"]);
        Assert.Equal("50001,50002", copia.NodosSl);
        Assert.Equal(@"C:\Program Files\Seidor\Detector", copia.RutaInstalacion);
        Assert.Equal("AB12-CD34-EF56", copia.BackendCodigo);
    }

    [Fact]
    public void LeeComentariosBomYClavesDesconocidas()
    {
        var texto = "\uFEFF; comentario\r\n[General]\r\nRol = detector\r\nraro=1\r\n# otro\r\n[otra]\r\nx=2\r\n[nodos_sl]\r\npuertos=50001\r\n";
        var r = Respuestas.Leer(texto);
        Assert.Equal("detector", r.Rol);
        Assert.Equal("50001", r.NodosSl);
        Assert.Equal(["general.raro", "otra.x"], r.ClavesDesconocidas);
    }

    [Theory]
    [InlineData("[general\r\nrol=x")]
    [InlineData("rol=x")]
    [InlineData("[general]\r\nsinigual")]
    public void LineasMalFormadasDanError(string texto) =>
        Assert.Throws<RespuestasInvalidasException>(() => Respuestas.Leer(texto));

    [Fact]
    public void ToStringNoVuelcaElContenido() =>
        Assert.DoesNotContain("AB12", new Respuestas { BackendCodigo = "AB12-CD34-EF56" }.ToString());
}

public class SalidaPasosTests
{
    [Fact]
    public void JsonEmiteUnaLineaPorEventoYOcultaSecretos()
    {
        var consola = new FakeConsole();
        var salida = new SalidaPasos(consola, json: true);
        salida.OcultarSecreto("AB12-CD34-EF56");
        salida.OcultarSecreto("test-token-0001");
        salida.Inicio("alta", "Canjeando AB12-CD34-EF56");
        salida.Ok("alta", "Token test-token-0001 guardado en 'ñandú'");
        salida.Aviso("puertos", "No escucha 50003");

        Assert.Equal(3, consola.Salida.Count);
        var primera = JsonDocument.Parse(consola.Salida[0]).RootElement;
        Assert.Equal("alta", primera.GetProperty("paso").GetString());
        Assert.Equal("inicio", primera.GetProperty("estado").GetString());
        Assert.Equal("Canjeando ***", primera.GetProperty("mensaje").GetString());
        Assert.Contains("ñandú", consola.Salida[1]);
        Assert.Equal("aviso", JsonDocument.Parse(consola.Salida[2]).RootElement.GetProperty("estado").GetString());
        Assert.DoesNotContain("AB12", consola.Todo);
        Assert.DoesNotContain("test-token", consola.Todo);
        Assert.Equal(CodigoSalida.CorrectoConAvisos, salida.CodigoValidacion());
    }

    [Fact]
    public void TextoLegibleSeparaErroresEnStderrYDaCodigoUno()
    {
        var consola = new FakeConsole();
        var salida = new SalidaPasos(consola, json: false);
        salida.Hallazgo(Hallazgo.Ok("a", "bien"));
        salida.Hallazgo(Hallazgo.Error("nodos_sl.puertos", Validadores.TextoSinRangos));
        Assert.Equal("[ok] a: bien", consola.Salida.Single());
        Assert.Contains("No ranges", consola.Errores.Single());
        Assert.Equal(CodigoSalida.ErrorValidacion, salida.CodigoValidacion());
        Assert.Equal(0, (int)CodigoSalida.Correcto);
        Assert.Equal(1, (int)CodigoSalida.ErrorValidacion);
        Assert.Equal(2, (int)CodigoSalida.ErrorEjecucion);
        Assert.Equal(3, (int)CodigoSalida.CorrectoConAvisos);
    }
}

public class DoblesDelSistemaTests
{
    [Fact]
    public void ServiciosCicloDeVida()
    {
        var sm = new FakeServiceManager();
        Assert.Equal(Sistema.EstadoServicio.NoExiste, sm.Estado("S"));
        sm.Instalar(new Sistema.ServicioSpec("S", "Servicio", @"C:\x.exe", "run", "LocalSystem"));
        sm.Iniciar("S");
        Assert.Equal(Sistema.EstadoServicio.EnEjecucion, sm.Estado("S"));
        sm.Detener("S");
        sm.Eliminar("S");
        Assert.Equal(Sistema.EstadoServicio.NoExiste, sm.Estado("S"));
        Assert.Equal(["instalar S", "iniciar S", "detener S", "eliminar S"], sm.Operaciones);
        Assert.Throws<InvalidOperationException>(() => sm.Iniciar("S"));
    }

    [Fact]
    public void FicherosEnMemoria()
    {
        var fs = new FakeFileSystem();
        fs.CrearDirectorio(@"C:\d");
        fs.EscribirTexto(@"C:\d\a.ini", "hola");
        fs.RestringirAcceso(@"C:\d");
        Assert.True(fs.ExisteFichero(@"c:\D\A.INI"));
        Assert.Equal(4, fs.TamanoFichero(@"C:\d\a.ini"));
        Assert.Throws<IOException>(() => fs.BorrarDirectorio(@"C:\d", recursivo: false));
        fs.BorrarDirectorio(@"C:\d", recursivo: true);
        Assert.False(fs.ExisteFichero(@"C:\d\a.ini"));
        Assert.False(fs.ExisteDirectorio(@"C:\d"));
    }
}
