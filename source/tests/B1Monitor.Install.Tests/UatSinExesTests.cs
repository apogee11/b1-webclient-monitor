using System.Text.Json;
using System.Xml;
using B1Monitor.Common.Sistema;
using B1Monitor.Common.Sistema.Reales;
using B1Monitor.Common.Tests;
using B1Monitor.Common.Tls;
using B1Monitor.Install.Tests.Support;

namespace B1Monitor.Install.Tests;

/// <summary>
/// Instalación UAT sin ejecutables propios: la tarea programada que ejecuta el dotnet.exe firmado, la confianza en el primer uso
/// (<c>huella-backend</c>) que permite instalar el detector con solo la dirección del servidor, y la guardia de firmas del empaquetado.
/// </summary>
public class UatSinExesTests
{
    // ---------------------------------------------------------------- tarea programada

    [Fact]
    public void LaTareaLanzaElDotnetPrivadoConLaDll_Como_SYSTEM_ArrancaConElEquipoYSeReinicia()
    {
        var spec = new ServicioSpec("TestSeidorB1MonitorDetector", "Seidor <Detector> & Cía", @"C:\Program Files\Seidor\x\runtime\dotnet.exe",
            "\"C:\\Program Files\\Seidor\\x\\app\\B1Monitor.Detector.dll\" run --config \"C:\\ProgramData\\Seidor\\x\\config.json\"", "SYSTEM",
            CarpetaTrabajo: @"C:\Program Files\Seidor\x\app");

        var xml = TareaProgramadaReal.Xml(spec);

        var doc = new XmlDocument();
        doc.LoadXml(xml);                                         // XML válido aunque el nombre lleve < & á
        var ns = new XmlNamespaceManager(doc.NameTable);
        ns.AddNamespace("t", "http://schemas.microsoft.com/windows/2004/02/mit/task");
        Assert.NotNull(doc.SelectSingleNode("//t:BootTrigger", ns));
        // vigilante: el Programador NO reinicia un proceso que muere después de arrancar; este disparador repetido lo relanza
        Assert.Equal("PT2M", doc.SelectSingleNode("//t:TimeTrigger/t:Repetition/t:Interval", ns)!.InnerText);
        Assert.Equal("S-1-5-18", doc.SelectSingleNode("//t:Principal/t:UserId", ns)!.InnerText);
        Assert.Equal("PT0S", doc.SelectSingleNode("//t:ExecutionTimeLimit", ns)!.InnerText);          // sin límite de tiempo
        Assert.Equal("IgnoreNew", doc.SelectSingleNode("//t:MultipleInstancesPolicy", ns)!.InnerText);
        Assert.Equal("999", doc.SelectSingleNode("//t:RestartOnFailure/t:Count", ns)!.InnerText);
        Assert.Equal(spec.RutaExe, doc.SelectSingleNode("//t:Exec/t:Command", ns)!.InnerText);
        Assert.Equal(spec.Argumentos, doc.SelectSingleNode("//t:Exec/t:Arguments", ns)!.InnerText);
        Assert.Equal(spec.CarpetaTrabajo, doc.SelectSingleNode("//t:Exec/t:WorkingDirectory", ns)!.InnerText);
        Assert.Equal(spec.NombreMostrado, doc.SelectSingleNode("//t:RegistrationInfo/t:Description", ns)!.InnerText);
    }

    [Theory]
    [InlineData("SYSTEM", "S-1-5-18")]
    [InlineData("LocalSystem", "S-1-5-18")]
    [InlineData(@"NT AUTHORITY\LOCAL SERVICE", "S-1-5-19")]
    [InlineData(@"NT AUTHORITY\NETWORK SERVICE", "S-1-5-20")]
    public void SoloSeAdmitenCuentasDeServicioSinContrasena(string cuenta, string sid) =>
        Assert.Equal(sid, TareaProgramadaReal.SidDeCuenta(cuenta));

    [Fact]
    public void UnaCuentaDeUsuarioNoSeAdmiteParaLaTarea() =>
        Assert.Throws<ArgumentException>(() => TareaProgramadaReal.SidDeCuenta(@"WIN\administrador"));

    [Fact]
    public void LaTareaRealSoloTocaNombresSeidor()
    {
        var real = new TareaProgramadaReal();
        Assert.Throws<ArgumentException>(() => real.Estado("Microsoft\\Windows\\Defrag"));
        Assert.Throws<ArgumentException>(() => real.Detener("B1Gate"));
        Assert.Throws<ArgumentException>(() => real.Iniciar("MSSQLSERVER"));
        Assert.Equal(EstadoServicio.NoExiste, real.Estado("TestSeidorNoExisteNunca"));
    }

    // ---------------------------------------------------------------- huella-backend (confianza en el primer uso)

    [Fact]
    public async Task HuellaBackend_lee_la_huella_del_servidor_sin_enviarle_ningun_dato()
    {
        await using var servidor = new ServidorAltaFalso(EscenarioInstalacion.Codigo);
        var e = new EscenarioInstalacion();

        var codigo = await e.Comandos().EjecutarAsync(["huella-backend", "--url", $"https://127.0.0.1:{servidor.Puerto}", "--json"]);

        Assert.Equal(0, codigo);
        var j = JsonDocument.Parse(Assert.Single(e.Consola.Salida)).RootElement;
        Assert.Equal("ok", j.GetProperty("estado").GetString());
        Assert.Equal("127.0.0.1", j.GetProperty("host").GetString());
        Assert.Equal(servidor.Puerto.ToString(), j.GetProperty("puerto").GetString());
        Assert.Equal(servidor.Huella, j.GetProperty("huella").GetString());
        Assert.Empty(servidor.Peticiones);                  // solo el apretón TLS: ni una petición HTTP
    }

    [Fact]
    public async Task HuellaBackend_sin_puerto_usa_el_8899_y_pide_una_url_https()
    {
        var e = new EscenarioInstalacion();
        (string Host, int Puerto)? pedido = null;
        var comandos = new B1Monitor.Detector.Core.Instalacion.ComandosDetector(new B1Monitor.Detector.Core.Instalacion.EntornoComando
        {
            Fs = e.Fs, Servicios = e.Servicios, Consola = e.Consola, Sonda = e.Sonda, ApiLocal = e.Api, Version = "1",
            ObtenerHuella = (h, p, _) => { pedido = (h, p); return Task.FromResult(new string('c', 64)); },
        });

        Assert.Equal(0, await comandos.EjecutarAsync(["huella-backend", "--url", "https://srv-central.local", "--json"]));
        Assert.Equal(("srv-central.local", 8899), pedido);
        Assert.Equal(1, await comandos.EjecutarAsync(["huella-backend", "--url", "http://srv-central.local:8899", "--json"]));    // http: no
        Assert.Equal(1, await comandos.EjecutarAsync(["huella-backend", "--json"]));
    }

    [Fact]
    public async Task HuellaBackend_con_el_servidor_apagado_da_error_de_ejecucion_con_un_motivo_claro()
    {
        var e = new EscenarioInstalacion();
        var libre = B1Monitor.Detector.Tests.Support.PuertosLibres.Obtener();

        var codigo = await e.Comandos().EjecutarAsync(["huella-backend", "--url", $"https://127.0.0.1:{libre}", "--json"]);

        Assert.Equal(2, codigo);
        Assert.Contains(e.Consola.Errores.Concat(e.Consola.Salida), l => l.Contains("Could not connect"));
    }

    [Fact]
    public async Task HuellaServidor_devuelve_la_huella_del_certificado_presentado()
    {
        await using var servidor = new ServidorAltaFalso(EscenarioInstalacion.Codigo);
        Assert.Equal(servidor.Huella, await HuellaServidor.ObtenerAsync("127.0.0.1", servidor.Puerto));
    }

    // ---------------------------------------------------------------- guardia de firmas del empaquetado

    private static string Guardia => Path.Combine(B1Monitor.Detector.Tests.Support.RepoPaths.Raiz, "build", "guardia-firmas.ps1");

    private static (int Codigo, string Salida) EjecutarGuardia(string carpeta)
    {
        var (codigo, salida, errores) = PowerShellEjecutor.Ejecutar($$"""
            . '{{Guardia}}'
            $inf = Get-InfraccionesFirma -Carpeta '{{carpeta}}'
            "INFRACCIONES=$($inf.Count)"
            foreach ($i in $inf) { "- $($i.Ruta): $($i.Motivo)" }
            """);
        return (codigo, salida + errores);
    }

    [Fact]
    public void LaGuardiaAceptaEnsamblados_gestionados_sin_firma_y_el_dotnet_exe_firmado_de_Microsoft()
    {
        var carpeta = Path.Combine(Path.GetTempPath(), "guardia_ok_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(carpeta);
            File.Copy(typeof(B1Monitor.Common.Tls.ValidacionTls).Assembly.Location, Path.Combine(carpeta, "B1Monitor.Common.dll"));     // gestionado, sin firma
            File.Copy(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe"), Path.Combine(carpeta, "dotnet.exe"));
            File.WriteAllText(Path.Combine(carpeta, "LEEME.txt"), "no es un PE");

            var (codigo, salida) = EjecutarGuardia(carpeta);

            Assert.True(codigo == 0, salida);
            Assert.Contains("INFRACCIONES=0", salida);
        }
        finally
        {
            Directory.Delete(carpeta, true);
        }
    }

    [Fact]
    public void LaGuardiaRechazaUnaDllNativaSinFirma_y_unExeNoFirmadoAunqueSeaGestionado()
    {
        var carpeta = Path.Combine(Path.GetTempPath(), "guardia_mal_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(carpeta);
            // nativa sin firma: la que traía antes el producto (e_sqlite3.dll), si sigue en la caché de NuGet; si no, un .exe propio simulado
            var nativa = Directory.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages", "sqlitepclraw.lib.e_sqlite3"))
                ? Directory.GetFiles(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages", "sqlitepclraw.lib.e_sqlite3"), "e_sqlite3.dll", SearchOption.AllDirectories)
                    .FirstOrDefault(f => f.Contains("win-x64", StringComparison.Ordinal))
                : null;
            if (nativa is not null)
            {
                File.Copy(nativa, Path.Combine(carpeta, "e_sqlite3.dll"));
            }
            // un .exe gestionado sin firma (como el apphost B1Monitor.Detector.exe de antes): también debe fallar
            File.Copy(typeof(B1Monitor.Common.Tls.ValidacionTls).Assembly.Location, Path.Combine(carpeta, "B1Monitor.Detector.exe"));

            var (codigo, salida) = EjecutarGuardia(carpeta);

            Assert.True(codigo == 0, salida);
            Assert.Contains("B1Monitor.Detector.exe", salida);
            Assert.DoesNotContain("INFRACCIONES=0", salida);
            if (nativa is not null)
            {
                Assert.Contains("e_sqlite3.dll", salida);
            }
        }
        finally
        {
            Directory.Delete(carpeta, true);
        }
    }
}
