using System.Text.Json;
using B1Monitor.Common.Enroll;
using B1Monitor.Common.Sistema;
using B1Monitor.Detector.Core.Config;
using B1Monitor.Install.Tests.Support;

namespace B1Monitor.Install.Tests;

/// <summary>Subcomandos del detector sobre dobles (sin disco, sin servicios, sin red): init, validar, install-service, uninstall, status.</summary>
public class InstalacionConDoblesTests
{
    private const string TokenDePrueba = "test-token-0001";

    private static async Task<EscenarioInstalacion> Instalado(bool conServicio = true)
    {
        var e = new EscenarioInstalacion();
        Assert.Equal(0, await e.Ejecutar("init"));
        e.InstalarBinario();
        new AlmacenToken(e.Fs, e.Rutas.Token).Guardar(TokenDePrueba);
        if (conServicio)
        {
            Assert.Equal(0, await e.Ejecutar("install-service"));
        }
        e.Consola.Salida.Clear();
        return e;
    }

    [Fact]
    public async Task Validar_TodoCorrecto_Devuelve0_YNoEscribeNada()
    {
        var e = new EscenarioInstalacion();
        var ficherosAntes = e.Fs.Ficheros.Count;

        Assert.Equal(0, await e.Ejecutar("validar"));
        Assert.Equal(ficherosAntes, e.Fs.Ficheros.Count);
        Assert.False(e.Fs.ExisteDirectorio(e.Rutas.Datos));
    }

    [Fact]
    public async Task Validar_PuertoSinEscucha_SoloAvisa_Codigo3()
    {
        var e = new EscenarioInstalacion();
        e.QuitarEscucha(18951);

        Assert.Equal(3, await e.Ejecutar("validar"));
        Assert.Contains(e.Consola.Salida, l => l.Contains("[aviso]") && l.Contains("18951"));
    }

    [Fact]
    public async Task Validar_PuertoDuplicado_Bloquea_Codigo1()
    {
        var e = new EscenarioInstalacion();
        e.R.Servicios["tcli"] = e.R.Servicios["gate"];
        e.Guardar();

        Assert.Equal(1, await e.Ejecutar("validar"));
        Assert.Contains(e.Consola.Errores, l => l.Contains("18941"));
    }

    [Fact]
    public async Task Validar_NodoDuplicadoConUnServicio_Bloquea()
    {
        var e = new EscenarioInstalacion();
        e.R.NodosSl = "18951,18941";
        e.Guardar();

        Assert.Equal(1, await e.Ejecutar("validar"));
    }

    [Fact]
    public async Task Validar_RangoDeNodos_Bloquea_ConElTextoSinRangos()
    {
        var e = new EscenarioInstalacion();
        e.R.NodosSl = "18951-18953";
        e.Guardar();

        Assert.Equal(1, await e.Ejecutar("validar"));
        Assert.Contains(e.Consola.Errores, l => l.Contains("No ranges"));
    }

    [Theory]
    [InlineData("B1Gate")]
    [InlineData("MSSQLSERVER")]
    [InlineData("Seidor B1 Monitor")]
    public async Task Validar_NombreDeServicioQueNoEsDeSeidor_Bloquea(string nombre)
    {
        var e = new EscenarioInstalacion();
        e.R.NombreServicio = nombre;
        e.Guardar();

        Assert.Equal(1, await e.Ejecutar("validar"));
        Assert.Contains(e.Consola.Errores, l => l.Contains("general.nombre_servicio"));
    }

    [Fact]
    public async Task Validar_ConJson_CadaLineaEsUnEventoValido()
    {
        var e = new EscenarioInstalacion();
        e.QuitarEscucha(18951);

        Assert.Equal(3, await e.Ejecutar("validar", "--json"));
        Assert.NotEmpty(e.Consola.Salida);
        Assert.Empty(e.Consola.Errores);
        foreach (var linea in e.Consola.Salida)
        {
            var o = JsonDocument.Parse(linea).RootElement;
            Assert.Contains(o.GetProperty("estado").GetString(), new[] { "inicio", "ok", "aviso", "error" });
            Assert.False(string.IsNullOrEmpty(o.GetProperty("paso").GetString()));
            Assert.True(o.TryGetProperty("mensaje", out _));
        }
    }

    [Fact]
    public async Task ElExeDelDetectorRechazaUnRolDeBackend()
    {
        var e = new EscenarioInstalacion();
        e.R.Rol = "backend";
        e.Guardar();

        Assert.Equal(1, await e.Ejecutar("init"));
        Assert.False(e.Fs.ExisteFichero(e.Rutas.Config));
    }

    [Theory]
    [InlineData("")]
    [InlineData("hazlo")]
    public async Task SubcomandoDesconocidoOAusente_Codigo1(string comando)
    {
        var e = new EscenarioInstalacion();

        string[] args = comando.Length == 0 ? [] : [comando];

        Assert.Equal(1, await e.Comandos().EjecutarAsync(args));
        Assert.Contains(e.Consola.Errores, l => l.Contains("Usage:"));
    }

    [Fact]
    public async Task SinFicheroDeRespuestas_Codigo1()
    {
        var e = new EscenarioInstalacion();

        Assert.Equal(1, await e.Comandos().EjecutarAsync(["validar", "--respuestas", @"C:\no\existe.ini"]));
        Assert.Equal(1, await e.Comandos().EjecutarAsync(["validar"]));
    }

    [Fact]
    public async Task Init_CreaCarpetasConAcl_YEscribeConfigConElCatalogoElegido()
    {
        var e = new EscenarioInstalacion();

        Assert.Equal(0, await e.Ejecutar("init"));

        foreach (var carpeta in new[] { e.Rutas.Instalacion, e.Rutas.Datos, e.Rutas.Logs })
        {
            Assert.True(e.Fs.ExisteDirectorio(carpeta));
            Assert.Contains(carpeta, e.Fs.Restringidos);
        }
        var cfg = e.ConfigEscrita();
        Assert.Equal("det-sap-1", cfg.GetProperty("name").GetString());
        Assert.Equal(18901, cfg.GetProperty("listen_port").GetInt32());
        Assert.Equal("127.0.0.1", cfg.GetProperty("listen_host").GetString());
        Assert.Equal(5000, cfg.GetProperty("store_max_events").GetInt32());
        Assert.Equal(e.Rutas.BaseDatos, cfg.GetProperty("store_path").GetString());
        Assert.Equal(@"C:\B1MonitorTest\WebLogs", cfg.GetProperty("webclient_logs").GetString());
        Assert.Equal(e.Rutas.Token, cfg.GetProperty("install").GetProperty("token_file").GetString());

        var servicios = cfg.GetProperty("services");
        Assert.Equal(["gate", "tcli", "servicelayer"], servicios.EnumerateObject().Select(p => p.Name).ToArray());
        Assert.Equal([18941], servicios.GetProperty("gate").GetProperty("ports").EnumerateArray().Select(x => x.GetInt32()).ToArray());
        Assert.Equal([18950, 18951, 18952, 18953], servicios.GetProperty("servicelayer").GetProperty("ports").EnumerateArray().Select(x => x.GetInt32()).ToArray());
        Assert.Equal("tls", servicios.GetProperty("servicelayer").GetProperty("proto").GetString());

        var push = cfg.GetProperty("push");
        Assert.Equal("https://127.0.0.1:8899/api/ingest", push.GetProperty("backend_url").GetString());
        Assert.Equal(new string('a', 64), push.GetProperty("pinned_sha256").GetString());
        Assert.False(push.TryGetProperty("allow_insecure_http", out var inseguro) && inseguro.GetBoolean());
    }

    [Fact]
    public async Task Init_NoAutodetecta_UnServicioNoElegidoNoEstaEnElCatalogo()
    {
        var e = new EscenarioInstalacion();
        await e.Ejecutar("init");

        var servicios = e.ConfigEscrita().GetProperty("services");
        Assert.False(servicios.TryGetProperty("sql", out _));
        Assert.False(servicios.TryGetProperty("auth", out _));
    }

    [Fact]
    public async Task Init_NoLlevaToken_NiElCodigoDeAlta()
    {
        var e = new EscenarioInstalacion();
        await e.Ejecutar("init");

        var texto = e.Fs.LeerTexto(e.Rutas.Config);
        Assert.Equal("", e.ConfigEscrita().GetProperty("token").GetString());
        Assert.DoesNotContain(EscenarioInstalacion.Codigo, texto);
        Assert.DoesNotContain(EscenarioInstalacion.Codigo, e.Consola.Todo);
    }

    [Fact]
    public async Task Init_ConErrores_NoEscribeNada_Codigo1()
    {
        var e = new EscenarioInstalacion();
        e.R.Servicios["tcli"] = e.R.Servicios["gate"];
        e.Guardar();

        Assert.Equal(1, await e.Ejecutar("init"));
        Assert.False(e.Fs.ExisteDirectorio(e.Rutas.Datos));
        Assert.False(e.Fs.ExisteFichero(e.Rutas.Config));
    }

    [Fact]
    public async Task Init_PuertoSinEscucha_AvisaPeroEscribe_Codigo3()
    {
        var e = new EscenarioInstalacion();
        e.QuitarEscucha(18942);

        Assert.Equal(3, await e.Ejecutar("init"));
        Assert.True(e.Fs.ExisteFichero(e.Rutas.Config));
    }

    [Fact]
    public async Task Init_Repetido_ConservaClavesDesconocidasYElTokenManualDelConfig()
    {
        var e = new EscenarioInstalacion();
        await e.Ejecutar("init");
        var editado = e.Fs.LeerTexto(e.Rutas.Config).Replace("\"token\": \"\"", "\"token\": \"test-token-0001\",\n  \"_comment_mio\": \"nota\"");
        e.Fs.EscribirTexto(e.Rutas.Config, editado);

        Assert.Equal(0, await e.Ejecutar("init"));
        var cfg = e.ConfigEscrita();
        Assert.Equal("nota", cfg.GetProperty("_comment_mio").GetString());
        Assert.Equal(TokenDePrueba, cfg.GetProperty("token").GetString());
    }

    [Fact]
    public async Task Init_ModoManualConHttp_EscribeHttpYAllowInsecureHttp()
    {
        var e = new EscenarioInstalacion();
        e.R.BackendModo = "manual";
        e.R.BackendHuella = "";
        e.R.BackendCodigo = "";
        e.R.BackendInseguro = "1";
        e.Guardar();

        Assert.Equal(0, await e.Ejecutar("init"));
        var push = e.ConfigEscrita().GetProperty("push");
        Assert.Equal("http://127.0.0.1:8899/api/ingest", push.GetProperty("backend_url").GetString());
        Assert.True(push.GetProperty("allow_insecure_http").GetBoolean());
        Assert.False(push.TryGetProperty("pinned_sha256", out _));
    }

    [Fact]
    public async Task ModoManual_SinHuella_SoloSePermiteHttpHaciaEsteEquipo()
    {
        var e = new EscenarioInstalacion("backend.remoto.local");
        e.R.BackendModo = "manual";
        e.R.BackendHuella = "";
        e.R.BackendInseguro = "1";
        e.Guardar();

        Assert.Equal(1, await e.Ejecutar("validar"));
        Assert.Contains(e.Consola.Errores, l => l.Contains("backend.inseguro"));
    }

    [Fact]
    public async Task InstallService_InstalaCompleto_ConLaConfiguracionPedida()
    {
        var e = new EscenarioInstalacion();
        e.Guardar();
        await e.Ejecutar("init");
        e.InstalarBinario();
        new AlmacenToken(e.Fs, e.Rutas.Token).Guardar(TokenDePrueba);

        Assert.Equal(0, await e.Ejecutar("install-service"));

        Assert.Equal(EstadoServicio.EnEjecucion, e.Servicios.Estado("TestSeidorB1MonitorDetector"));
        Assert.Equal(["instalar TestSeidorB1MonitorDetector", "iniciar TestSeidorB1MonitorDetector"], e.Servicios.Operaciones);
        var spec = e.Servicios.Spec("TestSeidorB1MonitorDetector")!;
        Assert.Equal(@"NT AUTHORITY\LOCAL SERVICE", spec.Cuenta);       // modo logs por defecto: sin SYSTEM ni raw sockets
        Assert.True(spec.ReiniciarTrasFallo);
        Assert.Equal(e.Rutas.Dotnet, spec.RutaExe);
        Assert.Equal($"\"{e.Rutas.Dll}\" run --config \"{e.Rutas.Config}\"", spec.Argumentos);
        Assert.Contains("Detector", spec.NombreMostrado);
        Assert.True(e.Api.ComprobacionesSalud >= 1);
    }

    [Fact]
    public async Task InstallService_ModoLogs_DaPermisosMinimos_YNoTocaElAclDeSapSiYaSePuedeLeer()
    {
        var e = new EscenarioInstalacion();
        e.Guardar();
        await e.Ejecutar("init");
        e.InstalarBinario();
        new AlmacenToken(e.Fs, e.Rutas.Token).Guardar(TokenDePrueba);

        Assert.Equal(0, await e.Ejecutar("install-service"));

        const string cuenta = @"NT AUTHORITY\LOCAL SERVICE";
        Assert.Contains((e.Rutas.Datos, cuenta, DerechoAcceso.Modificacion), e.Fs.Concedidos);
        Assert.Contains((e.Rutas.Logs, cuenta, DerechoAcceso.Modificacion), e.Fs.Concedidos);
        Assert.Contains((e.Rutas.Instalacion, cuenta, DerechoAcceso.Lectura), e.Fs.Concedidos);
        Assert.Contains((e.Rutas.Token, cuenta, DerechoAcceso.Lectura), e.Fs.Concedidos);               // el token tiene ACL propia sin herencia
        Assert.DoesNotContain(e.Fs.Concedidos, c => c.Ruta == e.R.RutaLogsWebClient);          // los logs de SAP no se tocan
        var cfg = DetectorConfig.Leer(e.Fs.LeerTexto(e.Rutas.Config));
        Assert.False(cfg.Capture.Sniffer);
        Assert.False(cfg.Install!.WebclientLogsAclGranted);
    }

    [Fact]
    public async Task InstallService_ModoLogs_ConcedeLecturaDeLosLogsDeSapSoloSiNoLaTenia_YLaQuitaAlDesinstalar()
    {
        var e = new EscenarioInstalacion();
        e.Guardar();
        e.Fs.LecturaLibre.Clear();
        await e.Ejecutar("init");
        e.InstalarBinario();
        new AlmacenToken(e.Fs, e.Rutas.Token).Guardar(TokenDePrueba);

        Assert.Equal(3, await e.Ejecutar("install-service"));                                  // 3 = correcto con aviso (tocó el ACL de SAP)

        const string cuenta = @"NT AUTHORITY\LOCAL SERVICE";
        Assert.Contains((e.R.RutaLogsWebClient, cuenta, DerechoAcceso.Lectura), e.Fs.Concedidos);
        Assert.True(DetectorConfig.Leer(e.Fs.LeerTexto(e.Rutas.Config)).Install!.WebclientLogsAclGranted);

        await e.Ejecutar("uninstall");
        Assert.Contains((e.R.RutaLogsWebClient, cuenta), e.Fs.Revocados);
    }

    [Fact]
    public async Task InstallService_ConSniffer_UsaSystem_YNoConcedeNada()
    {
        var e = new EscenarioInstalacion();
        e.R.Sniffer = "1";
        e.Guardar();
        await e.Ejecutar("init");
        e.InstalarBinario();
        new AlmacenToken(e.Fs, e.Rutas.Token).Guardar(TokenDePrueba);

        Assert.Equal(0, await e.Ejecutar("install-service"));

        Assert.Equal("SYSTEM", e.Servicios.Spec("TestSeidorB1MonitorDetector")!.Cuenta);
        Assert.Empty(e.Fs.Concedidos);
        Assert.True(DetectorConfig.Leer(e.Fs.LeerTexto(e.Rutas.Config)).Capture.Sniffer);
    }

    [Fact]
    public async Task InstallService_ModoLogs_SinCarpetaDeLogsDeSap_AvisaClaramente()
    {
        var e = new EscenarioInstalacion();
        e.Guardar();
        e.Fs.BorrarDirectorio(e.R.RutaLogsWebClient, true);
        await e.Ejecutar("init");
        e.InstalarBinario();
        new AlmacenToken(e.Fs, e.Rutas.Token).Guardar(TokenDePrueba);

        Assert.Equal(3, await e.Ejecutar("install-service"));
        Assert.Contains("sees no calls without it", e.Consola.Todo, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InstallService_ConServicioYaExistente_Bloquea_SinTocarlo()
    {
        var e = new EscenarioInstalacion();
        await e.Ejecutar("init");
        e.InstalarBinario();
        new AlmacenToken(e.Fs, e.Rutas.Token).Guardar(TokenDePrueba);
        e.Servicios.Instalar(new ServicioSpec("TestSeidorB1MonitorDetector", "otro", @"C:\otro.exe", "", "LocalSystem"));
        e.Servicios.Operaciones.Clear();

        Assert.Equal(1, await e.Ejecutar("install-service"));
        Assert.Empty(e.Servicios.Operaciones);
        Assert.Contains(e.Consola.Errores, l => l.Contains("already exists"));
    }

    [Fact]
    public async Task InstallService_SegundaVez_Bloquea()
    {
        var e = await Instalado();

        Assert.Equal(1, await e.Ejecutar("install-service"));
        Assert.Equal(1, e.Servicios.Operaciones.Count(o => o.StartsWith("instalar", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task InstallService_PuertoDeLaApiDuplicado_BloqueaAntesDeInstalar()
    {
        var e = new EscenarioInstalacion();
        await e.Ejecutar("init");
        e.InstalarBinario();
        new AlmacenToken(e.Fs, e.Rutas.Token).Guardar(TokenDePrueba);
        e.R.ApiPuerto = e.R.Servicios["gate"];
        e.Guardar();

        Assert.Equal(1, await e.Ejecutar("install-service"));
        Assert.Empty(e.Servicios.Operaciones);
    }

    [Fact]
    public async Task InstallService_SinAlta_PideHacerloAntes_Codigo1()
    {
        var e = new EscenarioInstalacion();
        await e.Ejecutar("init");
        e.InstalarBinario();

        Assert.Equal(1, await e.Ejecutar("install-service"));
        Assert.Contains(e.Consola.Errores, l => l.Contains("alta"));
        Assert.Empty(e.Servicios.Operaciones);
    }

    [Fact]
    public async Task InstallService_SinElBinarioInstalado_Codigo1()
    {
        var e = new EscenarioInstalacion();
        await e.Ejecutar("init");
        new AlmacenToken(e.Fs, e.Rutas.Token).Guardar(TokenDePrueba);

        Assert.Equal(1, await e.Ejecutar("install-service"));
        Assert.Empty(e.Servicios.Operaciones);
    }

    [Fact]
    public async Task InstallService_PuertoSinEscucha_InstalaPeroAvisa_Codigo3()
    {
        var e = new EscenarioInstalacion();
        await e.Ejecutar("init");
        e.InstalarBinario();
        new AlmacenToken(e.Fs, e.Rutas.Token).Guardar(TokenDePrueba);
        e.QuitarEscucha(18952);

        Assert.Equal(3, await e.Ejecutar("install-service"));
        Assert.Equal(EstadoServicio.EnEjecucion, e.Servicios.Estado("TestSeidorB1MonitorDetector"));
    }

    [Fact]
    public async Task InstallService_SiNoResponde_Deshace_Codigo2_ConservandoLosDatos()
    {
        var e = new EscenarioInstalacion();
        await e.Ejecutar("init");
        e.InstalarBinario();
        new AlmacenToken(e.Fs, e.Rutas.Token).Guardar(TokenDePrueba);
        e.Api.Sana = false;

        Assert.Equal(2, await e.Ejecutar("install-service"));

        Assert.Equal(EstadoServicio.NoExiste, e.Servicios.Estado("TestSeidorB1MonitorDetector"));
        Assert.Equal(3, e.Api.ComprobacionesSalud);
        Assert.Contains("detener TestSeidorB1MonitorDetector", e.Servicios.Operaciones);
        Assert.True(e.Fs.ExisteFichero(e.Rutas.Config));
        Assert.True(e.Fs.ExisteFichero(e.Rutas.Token));
    }

    [Fact]
    public async Task Uninstall_SinPurge_QuitaElServicio_YConservaLosDatos()
    {
        var e = await Instalado();

        Assert.Equal(0, await e.Ejecutar("uninstall"));

        Assert.Equal(EstadoServicio.NoExiste, e.Servicios.Estado("TestSeidorB1MonitorDetector"));
        Assert.Equal(["detener TestSeidorB1MonitorDetector", "eliminar TestSeidorB1MonitorDetector"], e.Servicios.Operaciones.Skip(2));
        Assert.True(e.Fs.ExisteFichero(e.Rutas.Config));
        Assert.True(e.Fs.ExisteFichero(e.Rutas.Token));
        Assert.True(e.Fs.ExisteDirectorio(e.Rutas.Datos));
    }

    [Fact]
    public async Task Uninstall_ConPurge_BorraTambienDatosYLogs()
    {
        var e = await Instalado();
        e.Fs.EscribirTexto(Path.Combine(e.Rutas.Logs, "detector.log"), "x");

        Assert.Equal(0, await e.Ejecutar("uninstall", "--purge"));

        Assert.Equal(EstadoServicio.NoExiste, e.Servicios.Estado("TestSeidorB1MonitorDetector"));
        Assert.False(e.Fs.ExisteDirectorio(e.Rutas.Datos));
        Assert.False(e.Fs.ExisteFichero(e.Rutas.Config));
        Assert.False(e.Fs.ExisteFichero(e.Rutas.Token));
        Assert.False(e.Fs.ExisteDirectorio(e.Rutas.Logs));
        Assert.False(e.Fs.ExisteFichero(Path.Combine(e.Rutas.Logs, "detector.log")));
        Assert.True(e.Fs.ExisteDirectorio(e.Rutas.Instalacion));
    }

    [Fact]
    public async Task Uninstall_ServicioNoInstalado_Avisa_Codigo3_Idempotente()
    {
        var e = new EscenarioInstalacion();

        Assert.Equal(3, await e.Ejecutar("uninstall"));
        Assert.Empty(e.Servicios.Operaciones);
    }

    [Fact]
    public async Task Uninstall_Purge_RechazaCarpetasPeligrosas()
    {
        var e = await Instalado();
        e.R.RutaDatos = @"C:\";
        e.Guardar();

        Assert.Equal(1, await e.Ejecutar("uninstall", "--purge"));
        Assert.Equal(EstadoServicio.EnEjecucion, e.Servicios.Estado("TestSeidorB1MonitorDetector"));
    }

    [Fact]
    public async Task Uninstall_NoTocaServiciosQueNoSonDeSeidor()
    {
        var e = new EscenarioInstalacion();
        e.R.NombreServicio = "B1Gate";
        e.Guardar();
        e.Servicios.Instalar(new ServicioSpec("B1Gate", "SAP", @"C:\sap.exe", "", "LocalSystem"));
        e.Servicios.Operaciones.Clear();

        Assert.Equal(1, await e.Ejecutar("uninstall"));
        Assert.Empty(e.Servicios.Operaciones);
    }

    [Fact]
    public async Task Status_ServicioEnEjecucion_MuestraVersionUltimoPushColaYDescartes()
    {
        var e = await Instalado();
        e.Api.Estado = JsonDocument.Parse("""
            {"queue": 12, "dropped": 0, "push": {"enabled": true, "last_success": 1760000000.5, "purged_unacked_total": 0, "last_error": null}}
            """).RootElement;

        Assert.Equal(0, await e.Ejecutar("status"));

        var todo = e.Consola.Todo;
        Assert.Contains("1.2.3-prueba", todo);
        Assert.Contains("running", todo);
        Assert.Contains("Last successful push", todo);
        Assert.Contains("capture queue: 12", todo);
        Assert.Contains("No drops", todo);
    }

    [Fact]
    public async Task Status_ConDescartes_Avisa_Codigo3()
    {
        var e = await Instalado();
        e.Api.Estado = JsonDocument.Parse("""
            {"queue": 0, "dropped": 7, "push": {"enabled": true, "last_success": null, "purged_unacked_total": 3, "last_error": "backend answered 500"}}
            """).RootElement;

        Assert.Equal(3, await e.Ejecutar("status"));
        Assert.Contains("dropped: 7", e.Consola.Todo);
        Assert.Contains("purged unsent: 3", e.Consola.Todo);
        Assert.Contains("backend answered 500", e.Consola.Todo);
    }

    [Fact]
    public async Task Status_ServicioDetenido_Avisa_YNoInstalado_EsError()
    {
        var e = await Instalado();
        e.Servicios.Detener("TestSeidorB1MonitorDetector");
        Assert.Equal(3, await e.Ejecutar("status"));

        e.Servicios.Eliminar("TestSeidorB1MonitorDetector");
        Assert.Equal(2, await e.Ejecutar("status"));
    }

    [Fact]
    public async Task Status_ApiQueNoResponde_Avisa()
    {
        var e = await Instalado();
        e.Api.Estado = null;

        Assert.Equal(3, await e.Ejecutar("status"));
        Assert.Contains("local API did not answer", e.Consola.Todo);
    }

    [Fact]
    public async Task ElFlujoCompleto_Init_InstallService_Uninstall_DejaTodoComoAntes()
    {
        var e = new EscenarioInstalacion();
        Assert.Equal(0, await e.Ejecutar("init"));
        e.InstalarBinario();
        new AlmacenToken(e.Fs, e.Rutas.Token).Guardar(TokenDePrueba);
        Assert.Equal(0, await e.Ejecutar("install-service"));
        Assert.Equal(0, await e.Ejecutar("uninstall", "--purge"));

        Assert.Equal(EstadoServicio.NoExiste, e.Servicios.Estado("TestSeidorB1MonitorDetector"));
        Assert.False(e.Fs.ExisteDirectorio(e.Rutas.Datos));
        Assert.False(e.Fs.ExisteDirectorio(e.Rutas.Logs));
    }

    // ------------------------------------------------------------------ seguridad de rutas
    public static TheoryData<string> CarpetasDeSistema() => new()
    {
        @"C:\Windows",
        @"C:\Windows\",
        @"C:\Windows\System32",
        @"C:\Windows\Temp\..\System32",
        @"C:\Program Files",
        @"C:\Program Files (x86)",
        @"C:\ProgramData",
        @"C:\Users",
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
    };

    [Theory]
    [MemberData(nameof(CarpetasDeSistema))]
    public async Task Validar_CarpetasDeSistema_Bloquean_EnDatosLogsEInstalacion(string ruta)
    {
        foreach (var campo in new[] { "ruta_datos", "ruta_logs", "ruta_instalacion" })
        {
            var e = new EscenarioInstalacion();
            switch (campo)
            {
                case "ruta_datos": e.R.RutaDatos = ruta; break;
                case "ruta_logs": e.R.RutaLogs = ruta; break;
                default: e.R.RutaInstalacion = ruta; break;
            }
            e.Guardar();

            Assert.Equal(1, await e.Ejecutar("validar"));
            Assert.Contains(e.Consola.Errores, l => l.Contains(campo) && l.Contains("system folder"));
            Assert.Equal(1, await e.Ejecutar("init"));
            Assert.Empty(e.Fs.Restringidos);
        }
    }

    [Fact]
    public async Task Validar_SubcarpetaPropiaDentroDeProgramFiles_EsValida()
    {
        var e = new EscenarioInstalacion();
        e.R.RutaInstalacion = @"C:\Program Files\Seidor\Detector";
        e.R.RutaDatos = @"C:\ProgramData\Seidor\Detector";
        e.R.RutaLogs = @"C:\ProgramData\Seidor\Detector-logs";
        e.Guardar();

        Assert.Equal(0, await e.Ejecutar("validar"));
    }

    [Theory]
    [InlineData(@"C:\B1MonitorTest\Datos", @"C:\B1MonitorTest\Datos")]
    [InlineData(@"C:\B1MonitorTest\Datos\Logs", @"C:\B1MonitorTest\Datos")]
    [InlineData(@"C:\B1MonitorTest\Datos\..\Datos", @"C:\B1MonitorTest\Datos")]
    public async Task Validar_DatosYLogsNoPuedenSerLaMismaCarpetaNiLosDatosEstarDentroDeLosLogs(string datos, string logs)
    {
        var e = new EscenarioInstalacion();
        e.R.RutaDatos = datos;
        e.R.RutaLogs = logs;
        e.Guardar();

        Assert.Equal(1, await e.Ejecutar("validar"));
        Assert.Contains(e.Consola.Errores, l => l.Contains("ruta_logs") && l.Contains("same folder"));
    }

    [Theory]
    [InlineData(@"C:\B1MonitorTest\Datos\Detector", @"C:\B1MonitorTest\Datos")]
    [InlineData(@"C:\B1MonitorTest\Logs", @"C:\B1MonitorTest")]
    [InlineData(@"C:\B1MonitorTest\Detector", @"C:\B1MonitorTest\Detector")]
    public async Task Validar_InstalacionNoPuedeCoincidirNiAnidarseConDatosOLogs(string instalacion, string datos)
    {
        var e = new EscenarioInstalacion();
        e.R.RutaInstalacion = instalacion;
        e.R.RutaDatos = datos;
        e.Guardar();

        Assert.Equal(1, await e.Ejecutar("validar"));
    }

    [Theory]
    [InlineData(@"C:\Windows")]
    [InlineData(@"C:\Program Files")]
    public async Task Uninstall_Purge_RechazaCarpetasDeSistema_SinTocarNada(string peligrosa)
    {
        var e = await Instalado();
        e.R.RutaDatos = peligrosa;
        e.Guardar();

        Assert.Equal(1, await e.Ejecutar("uninstall", "--purge"));

        Assert.Equal(EstadoServicio.EnEjecucion, e.Servicios.Estado("TestSeidorB1MonitorDetector"));
        Assert.Contains(e.Consola.Errores, l => l.Contains("system folder"));
    }

    [Fact]
    public async Task Validar_LogsDentroDeDatos_EsValido()
    {
        var e = new EscenarioInstalacion();
        e.R.RutaLogs = Path.Combine(e.Rutas.Datos, "logs");
        e.Guardar();

        Assert.Equal(0, await e.Ejecutar("validar"));
    }

    [Fact]
    public async Task Uninstall_Purge_ConLogsDentroDeDatos_BorraAmbosYNoLaInstalacion()
    {
        var e = new EscenarioInstalacion();
        e.R.RutaLogs = Path.Combine(e.Rutas.Datos, "logs");
        e.Guardar();
        Assert.Equal(0, await e.Ejecutar("init"));
        e.InstalarBinario();
        new AlmacenToken(e.Fs, e.Rutas.Token).Guardar(TokenDePrueba);
        e.Fs.EscribirTexto(Path.Combine(e.R.RutaLogs, "detector.log"), "x");

        Assert.Equal(3, await e.Ejecutar("uninstall", "--purge"));      // 3 = servicio no instalado

        Assert.False(e.Fs.ExisteDirectorio(e.Rutas.Datos));
        Assert.False(e.Fs.ExisteDirectorio(e.R.RutaLogs));
        Assert.True(e.Fs.ExisteDirectorio(e.Rutas.Instalacion));
    }

    [Fact]
    public async Task Uninstall_Purge_RechazaDatosDentroDeLogs()
    {
        var e = await Instalado();
        e.R.RutaDatos = Path.Combine(e.Rutas.Logs, "datos");
        e.Guardar();

        Assert.Equal(1, await e.Ejecutar("uninstall", "--purge"));
        Assert.Equal(EstadoServicio.EnEjecucion, e.Servicios.Estado("TestSeidorB1MonitorDetector"));
        Assert.True(e.Fs.ExisteFichero(e.Rutas.Config));
    }

    [Fact]
    public async Task Uninstall_Purge_SeNiegaSiLosDatosNoTienenMarcaDelDetector_SinBorrarNada()
    {
        var e = await Instalado();
        foreach (var marca in new[] { e.Rutas.Config, e.Rutas.Token, e.Rutas.BaseDatos })
        {
            e.Fs.BorrarFichero(marca);
        }
        var ajeno = Path.Combine(e.Rutas.Datos, "contabilidad.xlsx");
        e.Fs.EscribirTexto(ajeno, "no tocar");

        Assert.Equal(1, await e.Ejecutar("uninstall", "--purge"));

        Assert.True(e.Fs.ExisteFichero(ajeno));
        Assert.True(e.Fs.ExisteDirectorio(e.Rutas.Datos));
        Assert.Equal(EstadoServicio.EnEjecucion, e.Servicios.Estado("TestSeidorB1MonitorDetector"));
        Assert.Contains(e.Consola.Errores, l => l.Contains("does not look like the detector"));
    }

    [Fact]
    public async Task Uninstall_Purge_SeNiegaSiLosLogsTienenFicherosQueNoSonLog_SinBorrarNada()
    {
        var e = await Instalado();
        var ajeno = Path.Combine(e.Rutas.Logs, "notas.docx");
        e.Fs.EscribirTexto(ajeno, "no tocar");

        Assert.Equal(1, await e.Ejecutar("uninstall", "--purge"));

        Assert.True(e.Fs.ExisteFichero(ajeno));
        Assert.True(e.Fs.ExisteFichero(e.Rutas.Config));
        Assert.Equal(EstadoServicio.EnEjecucion, e.Servicios.Estado("TestSeidorB1MonitorDetector"));
    }

    [Fact]
    public async Task Uninstall_Purge_ConCarpetasInexistentesOVacias_NoDaError()
    {
        var e = new EscenarioInstalacion();
        e.Fs.CrearDirectorio(e.Rutas.Logs);

        Assert.Equal(3, await e.Ejecutar("uninstall", "--purge"));      // 3 = solo el aviso de servicio no instalado

        Assert.False(e.Fs.ExisteDirectorio(e.Rutas.Logs));
    }

    // ------------------------------------------------------------------ install-service y el puerto de la API local
    [Fact]
    public async Task InstallService_CompruebaLaSaludConElTokenYElNombreDeLaInstalacion()
    {
        var e = new EscenarioInstalacion();
        await e.Ejecutar("init");
        e.InstalarBinario();
        new AlmacenToken(e.Fs, e.Rutas.Token).Guardar(TokenDePrueba);

        Assert.Equal(0, await e.Ejecutar("install-service"));

        Assert.Equal((TokenDePrueba, "det-sap-1"), e.Api.UltimaComprobacion);
        Assert.DoesNotContain(TokenDePrueba, e.Consola.Todo);
    }

    [Fact]
    public async Task InstallService_SiOtroProcesoOcupaElPuertoDeLaApi_Bloquea_SinRegistrarNada()
    {
        var e = new EscenarioInstalacion();
        await e.Ejecutar("init");
        e.InstalarBinario();
        new AlmacenToken(e.Fs, e.Rutas.Token).Guardar(TokenDePrueba);
        e.Escuchar(18901);

        Assert.Equal(1, await e.Ejecutar("install-service"));

        Assert.Empty(e.Servicios.Operaciones);
        Assert.Contains(e.Consola.Errores, l => l.Contains("18901") && l.Contains("in use"));
    }

    [Fact]
    public async Task Validar_PuertoDeLaApiOcupadoYServicioNoInstalado_Avisa_PeroConElServicioInstaladoNo()
    {
        var e = new EscenarioInstalacion();
        e.Escuchar(18901);
        Assert.Equal(3, await e.Ejecutar("validar"));
        Assert.Contains(e.Consola.Salida, l => l.Contains("[aviso]") && l.Contains("18901"));

        var instalado = await Instalado();
        instalado.Escuchar(18901);                       // lo ocupa el propio servicio ya instalado
        Assert.Equal(1, await instalado.Ejecutar("validar"));   // ya hay instalación: se niega (ver InstalacionDetectorServicesTests)
    }
}
