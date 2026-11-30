using System.Text.Json;
using B1Monitor.Backend.Core.Comandos;
using B1Monitor.Common.Sistema;
using B1Monitor.Common.Sistema.Fakes;
using B1Monitor.Install.Tests.Support;

namespace B1Monitor.Install.Tests;

/// <summary>Subcomandos del backend (PLAN C2) sobre dobles: sin disco, servicios ni cortafuegos reales.</summary>
public class InstalacionBackendConDoblesTests
{
    private static List<JsonElement> Eventos(EscenarioBackend e) =>
        e.Consola.Salida.Select(l => JsonDocument.Parse(l).RootElement).ToList();

    private static bool Hay(EscenarioBackend e, string paso, string estado) =>
        Eventos(e).Any(x => x.GetProperty("paso").GetString() == paso && x.GetProperty("estado").GetString() == estado);

    // ---------------------------------------------------------------- validar

    [Fact]
    public async Task Validar_todo_correcto_da_0_y_no_escribe_nada()
    {
        var e = new EscenarioBackend();
        Assert.Equal(0, await e.Ejecutar("validar", "--json"));
        Assert.Empty(e.Servicios.Operaciones);
        Assert.Empty(e.Fs.Restringidos);         // validar no escribe nada
    }

    [Fact]
    public async Task Validar_con_el_puerto_ocupado_por_otro_proceso_bloquea()
    {
        var e = new EscenarioBackend { Sonda = new FakePortProbe(18500) };
        Assert.Equal(1, await e.Ejecutar("validar", "--json"));
        Assert.True(Hay(e, "servidor.puerto", "error"));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("70000")]
    [InlineData("abc")]
    public async Task Validar_con_un_puerto_fuera_de_rango_bloquea(string puerto)
    {
        var e = new EscenarioBackend(puerto);
        Assert.Equal(1, await e.Ejecutar("validar", "--json"));
        Assert.True(Hay(e, "servidor.puerto", "error"));
    }

    [Fact]
    public async Task Validar_si_ya_hay_instalacion_se_niega_y_remite_al_desinstalador()
    {
        var e = new EscenarioBackend();
        e.Servicios.Instalar(new ServicioSpec(e.R.NombreServicio, "x", @"C:\x.exe", "", "LocalSystem"));
        Assert.Equal(1, await e.Ejecutar("validar", "--json"));
        var msg = Eventos(e).Single(x => x.GetProperty("paso").GetString() == "instalacion").GetProperty("mensaje").GetString()!;
        Assert.Contains("seidor-sbo-webclient-monitor-central-server-uninstall.ps1", msg);
    }

    [Fact]
    public async Task Validar_carpetas_peligrosas_o_no_escribibles_bloquean()
    {
        var e = new EscenarioBackend();
        e.R.RutaDatos = @"C:\Windows";
        e.Guardar();
        Assert.Equal(1, await e.Ejecutar("validar", "--json"));
        Assert.True(Hay(e, "general.ruta_datos", "error"));

        e = new EscenarioBackend();
        e.Fs.SinEscritura.Add(@"C:\B1MonitorTest\Backend");
        Assert.Equal(1, await e.Ejecutar("validar", "--json"));
        Assert.True(Hay(e, "general.ruta_datos", "error"));
    }

    [Fact]
    public async Task Validar_con_datos_conservados_los_reutiliza_con_un_aviso()
    {
        var e = new EscenarioBackend();
        e.Fs.EscribirTexto(e.Rutas.BaseDatos, "x");
        Assert.Equal(3, await e.Ejecutar("validar", "--json"));
        Assert.True(Hay(e, "datos", "aviso"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(31)]
    public async Task Validar_la_retencion_debe_estar_entre_1_y_30_dias(int dias)
    {
        var e = new EscenarioBackend();
        e.R.ServidorRetencionDias = dias.ToString();
        e.Guardar();
        Assert.Equal(1, await e.Ejecutar("validar", "--json"));
        Assert.True(Hay(e, "servidor.retencion_dias", "error"));
    }

    [Fact]
    public async Task Validar_el_pfx_comprueba_el_fichero_y_la_contrasena_sin_imprimirla()
    {
        var e = new EscenarioBackend();
        e.R.ServidorCertificado = "pfx";
        e.R.ServidorRutaPfx = @"C:\certs\propio.pfx";
        e.Guardar();
        Assert.Equal(1, await e.Ejecutar("validar", "--json"));
        Assert.True(Hay(e, "servidor.ruta_pfx", "error"));        // no existe

        e = new EscenarioBackend();
        e.R.ServidorCertificado = "pfx";
        e.R.ServidorRutaPfx = @"C:\certs\propio.pfx";
        e.Guardar();
        e.Fs.TamanosFalsos[e.R.ServidorRutaPfx] = 3000;
        e.EntradaEstandar = "contrasena-mala-secreta";
        Assert.Equal(1, await e.Ejecutar("validar", "--json", "--pfx-stdin"));
        Assert.True(Hay(e, "servidor.pfx_contrasena", "error"));
        Assert.DoesNotContain("contrasena-mala-secreta", e.Consola.Todo);

        e.Consola.Salida.Clear();
        e.EntradaEstandar = FakeCertificados.ContrasenaBuena;
        Assert.Equal(0, await e.Ejecutar("validar", "--json", "--pfx-stdin"));
        Assert.True(Hay(e, "servidor.pfx_contrasena", "ok"));
        Assert.DoesNotContain(FakeCertificados.ContrasenaBuena, e.Consola.Todo);
    }

    // ---------------------------------------------------------------- init

    [Fact]
    public async Task Init_crea_carpetas_restringidas_config_ajustes_y_certificado()
    {
        var e = new EscenarioBackend("18511");
        Assert.Equal(0, await e.Ejecutar("init", "--json"));

        Assert.Equal(new[] { e.Rutas.Instalacion, e.Rutas.Datos, e.Rutas.Logs }.Order(), e.Fs.Restringidos.Order());
        var cfg = JsonDocument.Parse(e.Fs.LeerTexto(e.Rutas.Config)).RootElement;
        Assert.Equal(18511, cfg.GetProperty("listen_port").GetInt32());
        Assert.Equal("0.0.0.0", cfg.GetProperty("listen_host").GetString());
        Assert.Equal(e.Rutas.Datos, cfg.GetProperty("data_dir").GetString());
        Assert.Equal("srv-central", cfg.GetProperty("public_host").GetString());
        Assert.True(cfg.GetProperty("tls").GetProperty("enabled").GetBoolean());
        Assert.Equal(7 * 86400, JsonDocument.Parse(e.Fs.LeerTexto(e.Rutas.Ajustes)).RootElement.GetProperty("retention_seconds").GetInt32());
        Assert.Single(e.Certificados.Llamadas);
        Assert.Contains("nombres=srv-central", e.Certificados.Llamadas[0]);
        Assert.True(e.Certificados.Estado(e.Rutas.Tls).Existe);
        Assert.Empty(e.Servicios.Operaciones);                  // init no registra servicios
    }

    [Fact]
    public async Task Init_con_un_host_publico_que_es_una_IP_lo_pone_en_el_SAN_como_IP()
    {
        var e = new EscenarioBackend();
        e.R.ServidorHostPublico = "10.1.2.3";
        e.Guardar();
        Assert.Equal(0, await e.Ejecutar("init"));
        Assert.Contains("ips=10.1.2.3", e.Certificados.Llamadas.Single());
        Assert.Contains("nombres= ", e.Certificados.Llamadas.Single() + " ");
    }

    [Fact]
    public async Task Init_con_errores_no_escribe_nada()
    {
        var e = new EscenarioBackend { Sonda = new FakePortProbe(18500) };
        Assert.Equal(1, await e.Ejecutar("init", "--json"));
        Assert.Empty(e.Fs.Restringidos);
        Assert.False(e.Fs.ExisteFichero(e.Rutas.Config));
        Assert.Empty(e.Certificados.Llamadas);
    }

    [Fact]
    public async Task Init_conserva_claves_ajenas_del_config_y_los_ajustes_existentes()
    {
        var e = new EscenarioBackend();
        e.Fs.EscribirTexto(e.Rutas.Ajustes, "{\"retention_seconds\": 1234}");
        e.Fs.EscribirTexto(e.Rutas.Config, "{\"ring_events\": 99}");
        e.Certificados.Poner(e.Rutas.Tls, new string('d', 64));
        Assert.Equal(0, await e.Ejecutar("init"));
        Assert.Equal(99, JsonDocument.Parse(e.Fs.LeerTexto(e.Rutas.Config)).RootElement.GetProperty("ring_events").GetInt32());
        Assert.Contains("1234", e.Fs.LeerTexto(e.Rutas.Ajustes));
    }

    [Fact]
    public async Task Init_con_pfx_pide_la_contrasena_por_stdin_y_no_la_imprime()
    {
        var e = new EscenarioBackend();
        e.R.ServidorCertificado = "pfx";
        e.R.ServidorRutaPfx = @"C:\certs\propio.pfx";
        e.Guardar();
        e.Fs.TamanosFalsos[e.R.ServidorRutaPfx] = 3000;

        Assert.Equal(1, await e.Ejecutar("init", "--json"));            // sin contraseña
        Assert.False(e.Fs.ExisteFichero(e.Rutas.Config));

        e.EntradaEstandar = FakeCertificados.ContrasenaBuena;
        Assert.Equal(0, await e.Ejecutar("init", "--json", "--pfx-stdin"));
        Assert.Contains("importar", e.Certificados.Llamadas.Single());
        Assert.Equal(FakeCertificados.HuellaPfx, e.Certificados.Estado(e.Rutas.Tls).Huella);
        Assert.DoesNotContain(FakeCertificados.ContrasenaBuena, e.Consola.Todo);
    }

    // ---------------------------------------------------------------- install-service

    [Fact]
    public async Task InstallService_registra_la_tarea_con_LOCAL_SERVICE_da_permisos_minimos_y_comprueba_por_https()
    {
        var e = new EscenarioBackend("18512");
        await e.InstalarTodoAsync();
        var spec = e.Servicios.Spec(e.R.NombreServicio)!;
        Assert.Equal(@"NT AUTHORITY\LOCAL SERVICE", spec.Cuenta);
        Assert.Equal(e.Rutas.Dotnet, spec.RutaExe);                                   // el dotnet.exe firmado del runtime privado, no un exe propio
        Assert.EndsWith("dotnet.exe", spec.RutaExe);
        Assert.StartsWith($"\"{e.Rutas.Dll}\" run --config", spec.Argumentos);
        Assert.Equal(Path.GetDirectoryName(e.Rutas.Dll), spec.CarpetaTrabajo);
        Assert.Contains(e.Rutas.Config, spec.Argumentos);
        Assert.StartsWith("[PRUEBA] ", spec.NombreMostrado);
        Assert.Equal(EstadoServicio.EnEjecucion, e.Servicios.Estado(e.R.NombreServicio));

        Assert.Contains((e.Rutas.Datos, spec.Cuenta, DerechoAcceso.Modificacion), e.Fs.Concedidos);
        Assert.Contains((e.Rutas.Logs, spec.Cuenta, DerechoAcceso.Modificacion), e.Fs.Concedidos);
        Assert.Contains((e.Rutas.Instalacion, spec.Cuenta, DerechoAcceso.Lectura), e.Fs.Concedidos);
        Assert.Contains((e.Rutas.Tls, spec.Cuenta, DerechoAcceso.Lectura), e.Fs.Concedidos);
        Assert.True(e.Api.Consultas >= 1);
    }

    [Fact]
    public async Task InstallService_si_el_servidor_no_responde_deshace_el_servicio_y_conserva_los_datos()
    {
        var e = new EscenarioBackend();
        Assert.Equal(0, await e.Ejecutar("init"));
        e.InstalarBinario();
        e.Api.Responde = false;
        Assert.Equal(2, await e.Ejecutar("install-service", "--json"));
        Assert.Equal(EstadoServicio.NoExiste, e.Servicios.Estado(e.R.NombreServicio));
        Assert.True(e.Fs.ExisteFichero(e.Rutas.Config));
    }

    [Fact]
    public async Task InstallService_si_responde_otro_certificado_no_lo_da_por_bueno()
    {
        var e = new EscenarioBackend();
        Assert.Equal(0, await e.Ejecutar("init"));
        e.InstalarBinario();
        e.Api.HuellaQueSirve = new string('9', 64);
        Assert.Equal(2, await e.Ejecutar("install-service", "--json"));
        Assert.Equal(EstadoServicio.NoExiste, e.Servicios.Estado(e.R.NombreServicio));
    }

    [Fact]
    public async Task InstallService_sin_init_sin_binario_o_ya_instalado_se_niega_sin_tocar_nada()
    {
        var e = new EscenarioBackend();
        Assert.Equal(1, await e.Ejecutar("install-service", "--json"));
        Assert.Empty(e.Servicios.Operaciones);

        e = new EscenarioBackend();
        await e.InstalarTodoAsync();
        e.Servicios.Operaciones.Clear();
        Assert.Equal(1, await e.Ejecutar("install-service", "--json"));         // ya instalado
        Assert.Empty(e.Servicios.Operaciones);
    }

    // ---------------------------------------------------------------- uninstall

    [Fact]
    public async Task Uninstall_quita_servicio_y_conserva_los_datos()
    {
        var e = new EscenarioBackend();
        await e.InstalarTodoAsync();
        e.Fs.EscribirTexto(e.Rutas.BaseDatos, "bd");
        e.Consola.Salida.Clear();

        Assert.Equal(0, await e.Ejecutar("uninstall", "--json"));
        Assert.Equal(EstadoServicio.NoExiste, e.Servicios.Estado(e.R.NombreServicio));
        Assert.Contains(e.R.NombreServicio, e.Perfiles.Eliminados);       // el perfil de la cuenta virtual no se queda en ServiceProfiles
        Assert.True(e.Fs.ExisteFichero(e.Rutas.BaseDatos));
        Assert.True(e.Fs.ExisteFichero(e.Rutas.Config));
        Assert.True(Hay(e, "datos", "ok"));
    }

    [Fact]
    public async Task Uninstall_con_purge_borra_datos_y_logs_y_sin_instalacion_solo_avisa()
    {
        var e = new EscenarioBackend();
        await e.InstalarTodoAsync();
        e.Fs.EscribirTexto(e.Rutas.BaseDatos, "bd");
        e.Fs.EscribirTexto(Path.Combine(e.Rutas.Logs, "a.log"), "log");
        Assert.Equal(0, await e.Ejecutar("uninstall", "--purge", "--json"));
        Assert.False(e.Fs.ExisteDirectorio(e.Rutas.Datos));
        Assert.False(e.Fs.ExisteFichero(e.Rutas.BaseDatos));
        Assert.Equal(3, await e.Ejecutar("uninstall", "--json"));                 // ya no estaba instalado
    }

    [Fact]
    public async Task Uninstall_con_purge_se_niega_a_borrar_una_carpeta_que_no_reconoce()
    {
        var e = new EscenarioBackend();
        await e.InstalarTodoAsync();
        e.Fs.EscribirTexto(Path.Combine(e.Rutas.Datos, "contabilidad.xlsx"), "x");
        e.Fs.BorrarFichero(e.Rutas.Config);
        e.Fs.BorrarFichero(e.Rutas.Ajustes);
        Assert.Equal(1, await e.Ejecutar("uninstall", "--purge", "--json"));
        Assert.True(e.Fs.ExisteFichero(Path.Combine(e.Rutas.Datos, "contabilidad.xlsx")));
        Assert.Equal(EstadoServicio.EnEjecucion, e.Servicios.Estado(e.R.NombreServicio));    // no se hizo nada
    }

    [Fact]
    public async Task Uninstall_con_purge_rechaza_carpetas_del_sistema()
    {
        var e = new EscenarioBackend();
        e.R.RutaDatos = @"C:\Windows";
        e.Guardar();
        Assert.Equal(1, await e.Ejecutar("uninstall", "--purge", "--json"));
    }

    [Fact]
    public async Task Uninstall_no_toca_servicios_que_no_son_de_seidor()
    {
        var e = new EscenarioBackend();
        e.R.NombreServicio = "B1Gate";
        e.Guardar();
        e.Servicios.Instalar(new ServicioSpec("B1Gate", "SAP", @"C:\sap.exe", "", "LocalSystem"));
        Assert.Equal(1, await e.Ejecutar("uninstall", "--json"));
        Assert.Equal(EstadoServicio.Detenido, e.Servicios.Estado("B1Gate"));
    }

    // ---------------------------------------------------------------- status y cert

    [Fact]
    public async Task Status_informa_de_servicio_certificado_version_y_detectores()
    {
        var e = new EscenarioBackend();
        await e.InstalarTodoAsync();
        e.Consola.Salida.Clear();
        Assert.Equal(0, await e.Ejecutar("status", "--json"));
        Assert.True(Hay(e, "api", "ok"));
        Assert.Contains("3 detectors", Eventos(e).Single(x => x.GetProperty("paso").GetString() == "detectores").GetProperty("mensaje").GetString());

        e.Servicios.Detener(e.R.NombreServicio);
        Assert.Equal(3, await e.Ejecutar("status", "--json"));
        e.Servicios.Eliminar(e.R.NombreServicio);
        Assert.Equal(2, await e.Ejecutar("status", "--json"));
    }

    [Fact]
    public async Task Cert_sin_opciones_solo_muestra_y_con_renovar_avisa_de_que_cambia_la_huella()
    {
        var e = new EscenarioBackend();
        await e.InstalarTodoAsync();
        var antes = e.Certificados.Estado(e.Rutas.Tls).Huella;
        Assert.Equal(0, await e.Ejecutar("cert", "--json"));
        Assert.Equal(antes, e.Certificados.Estado(e.Rutas.Tls).Huella);

        Assert.Equal(3, await e.Ejecutar("cert", "--renovar", "--json"));
        Assert.NotEqual(antes, e.Certificados.Estado(e.Rutas.Tls).Huella);
        Assert.Contains(@"cuenta=NT AUTHORITY\LOCAL SERVICE", e.Certificados.Llamadas.Last());
    }

    // ---------------------------------------------------------------- general

    [Fact]
    public async Task Con_el_rol_equivocado_o_sin_respuestas_falla_con_1()
    {
        var e = new EscenarioBackend();
        e.R.Rol = "detector";
        e.Guardar();
        Assert.Equal(1, await e.Ejecutar("validar", "--json"));
        Assert.Equal(1, await e.Comandos().EjecutarAsync(["validar", "--respuestas", @"C:\no-existe.ini"]));
        Assert.Equal(1, await e.Comandos().EjecutarAsync(["validar"]));
        Assert.Equal(1, await e.Comandos().EjecutarAsync(["inventado"]));
    }
}
