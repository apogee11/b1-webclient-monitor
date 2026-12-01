using System.Text;
using System.Text.Json;
using B1Monitor.Common.Configuracion;
using B1Monitor.Detector.Tests.Support;
using B1Monitor.Install.Tests.Support;

namespace B1Monitor.Install.Tests;

/// <summary>
/// El contrato entre los exes y los scripts de instalación (PLAN §1.3, ADR 0009): los scripts parsean sin errores y llevan BOM
/// (PowerShell 5.1 lee un .ps1 sin BOM como ANSI), el fichero de respuestas que escribe PowerShell lo lee el exe y al revés, y
/// <c>validar --json</c> produce líneas <c>{paso,estado,mensaje}</c> con los códigos de salida 0/1/3 sin repetir el código de alta.
/// </summary>
public class ContratoExeScriptTests
{
    private const string Codigo = "AB12-CD34-EF56";

    private static string[] Scripts => Directory.GetFiles(PowerShellEjecutor.CarpetaInstaladores, "*.ps1", SearchOption.AllDirectories);

    [Fact]
    public void En_la_carpeta_installer_solo_se_ve_lo_que_ejecuta_IT()
    {
        Assert.Equal(["seidor-sbo-webclient-monitor-central-server.ps1", "seidor-sbo-webclient-monitor-services.ps1", "verify-install.ps1"],
            Directory.GetFiles(PowerShellEjecutor.CarpetaInstaladores).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Los_scripts_existen_y_llevan_BOM_UTF8()
    {
        Assert.Contains(Scripts, s => Path.GetFileName(s) == "comun.ps1");
        foreach (var s in Scripts)
        {
            var b = File.ReadAllBytes(s);
            Assert.True(b is [0xEF, 0xBB, 0xBF, ..], $"{Path.GetFileName(s)} no lleva BOM: Windows PowerShell 5.1 rompería los acentos (guarda el script como UTF-8 con BOM).");
        }
    }

    [Fact]
    public void Los_scripts_de_instalar_y_desinstalar_exigen_administrador_y_no_se_elevan_solos()
    {
        foreach (var s in Scripts.Where(x => Path.GetFileName(x).StartsWith("seidor-sbo-webclient-monitor-", StringComparison.Ordinal)))
        {
            var texto = File.ReadAllText(s);
            Assert.Contains("#Requires -RunAsAdministrator", texto);
            Assert.DoesNotContain("-Verb RunAs", texto, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Los_scripts_analizan_sin_errores_con_PowerShell_5_1()
    {
        var lista = string.Join(",", Scripts.Select(s => "'" + s + "'"));
        var (codigo, salida, errores) = PowerShellEjecutor.Ejecutar($$"""
            $total = 0
            foreach ($f in @({{lista}})) {
                $errs = $null; $tokens = $null
                [void][System.Management.Automation.Language.Parser]::ParseFile($f, [ref]$tokens, [ref]$errs)
                foreach ($e in $errs) { "ERROR $f : $($e.Message)"; $total++ }
            }
            "VERSION $($PSVersionTable.PSVersion.Major)"
            exit $total
            """);
        Assert.True(codigo == 0, salida + errores);
        Assert.Contains("VERSION 5", salida);
    }

    [Fact]
    public void El_ini_que_escribe_PowerShell_lo_lee_el_exe_y_viceversa()
    {
        var ini = Path.Combine(Path.GetTempPath(), "b1mon_ini_" + Guid.NewGuid().ToString("N") + ".ini");
        try
        {
            var (codigo, salida, errores) = PowerShellEjecutor.Ejecutar($$"""
                . '{{Path.Combine(PowerShellEjecutor.CarpetaLib, "comun.ps1")}}'
                $s = [ordered]@{
                    general = [ordered]@{ rol = 'detector'; nombre = 'equipo-ñ'; ruta_datos = 'C:\Datos con espacios\Acentos áé' }
                    backend = [ordered]@{ host = 'srv'; puerto = '8899'; codigo = '{{Codigo}}'; huella = '' }
                    servicios = [ordered]@{ gate = '4433'; tcli = '9902' }
                    nodos_sl = [ordered]@{ puertos = '50001,50002' }
                }
                Write-IniMonitor -Ruta '{{ini}}' -Secciones $s
                """);
            Assert.True(codigo == 0, salida + errores);

            var r = Respuestas.Leer(File.ReadAllText(ini, Encoding.UTF8));
            Assert.Equal("detector", r.Rol);
            Assert.Equal("equipo-ñ", r.Nombre);
            Assert.Equal(@"C:\Datos con espacios\Acentos áé", r.RutaDatos);
            Assert.Equal("srv", r.BackendHost);
            Assert.Equal("", r.BackendHuella);          // las claves vacías no se escriben
            Assert.Equal("4433", r.Servicios["gate"]);
            Assert.Equal("50001,50002", r.NodosSl);

            // y al revés: lo que escribe el exe lo lee Read-IniMonitor
            var original = new Respuestas { Rol = "backend", ServidorPuerto = "18500", RutaDatos = @"C:\Datos ñ" };
            File.WriteAllText(ini, original.Escribir(), new UTF8Encoding(false));
            (codigo, salida, errores) = PowerShellEjecutor.Ejecutar($$"""
                . '{{Path.Combine(PowerShellEjecutor.CarpetaLib, "comun.ps1")}}'
                $i = Read-IniMonitor -Ruta '{{ini}}'
                "$(Get-IniValor $i 'general' 'rol')|$(Get-IniValor $i 'servidor' 'puerto')|$(Get-IniValor $i 'general' 'ruta_datos')|$(Get-IniValor $i 'servidor' 'no_existe')|"
                """);
            Assert.True(codigo == 0, salida + errores);
            Assert.Equal(@"backend|18500|C:\Datos ñ||", salida.Trim());
        }
        finally
        {
            File.Delete(ini);
        }
    }

    [Fact]
    public void La_direccion_que_copia_el_servidor_central_se_pega_tal_cual_en_el_detector()
    {
        var (codigo, salida, errores) = PowerShellEjecutor.Ejecutar($$"""
            . '{{Path.Combine(PowerShellEjecutor.CarpetaLib, "comun.ps1")}}'
            foreach ($t in 'SRV:18899', 'srv', ' https://srv:9000/ ', '[::1]:7000', 'srv:', '') {
                $d = ConvertFrom-DireccionBackend $t
                "$($d.Host)|$($d.Puerto)"
            }
            """);
        Assert.True(codigo == 0, salida + errores);
        Assert.Equal(["SRV|18899", "srv|8899", "srv|9000", "::1|7000", "srv|", "|8899"],
            salida.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }

    [Fact]
    public void La_accion_del_boton_Install_no_es_un_cierre_y_ve_las_variables_del_script()
    {
        // Regresión: con GetNewClosure el botón Install del servidor central pasaba la clave de alta vacía.
        var acciones = Scripts.SelectMany(s => System.Text.RegularExpressions.Regex
            .Matches(File.ReadAllText(s).ReplaceLineEndings("\n"), @"Invoke-InstalacionAsistente -Accion \{[\s\S]*?\n    \}[^\n]*")
            .Select(m => m.Value)).ToList();
        Assert.Equal(2, acciones.Count);
        Assert.All(acciones, a => Assert.DoesNotContain("GetNewClosure", a));
    }

    [Fact]
    public void Las_lineas_del_registro_salen_en_ingles()
    {
        var (codigo, salida, errores) = PowerShellEjecutor.Ejecutar($$"""
            . '{{Path.Combine(PowerShellEjecutor.CarpetaLib, "comun.ps1")}}'
            Format-EventoPaso ([pscustomobject]@{ paso = 'copia'; estado = 'inicio'; mensaje = 'x' })
            Format-EventoPaso ([pscustomobject]@{ paso = 'general.ruta_datos'; estado = 'aviso'; mensaje = 'y' })
            Format-EventoPaso ([pscustomobject]@{ paso = 'nodos_sl.50001'; estado = 'ok'; mensaje = 'z' })
            """);
        Assert.True(codigo == 0, salida + errores);
        Assert.Equal(["[start] Copy files: x", "[warning] Data folder: y", "[ok] Service Layer node 50001: z"],
            salida.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }

    [Fact]
    public void Validar_con_json_produce_lineas_paso_estado_mensaje_y_los_codigos_de_salida_0_1_y_3()
    {
        Assert.True(File.Exists(PowerShellEjecutor.DllDetectorCompilado), "No está el ensamblado compilado del detector: " + PowerShellEjecutor.DllDetectorCompilado);
        var carpeta = Path.Combine(Path.GetTempPath(), "b1mon_contrato_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(carpeta);
        try
        {
            var correcto = Escribir(carpeta, "ok.ini", apiPuerto: PuertosLibres.Obtener().ToString(), servicioPuerto: PuertosLibres.Obtener().ToString());
            var conAviso = correcto;           // los puertos de los servicios no escuchan: solo avisos (3)
            var conError = Escribir(carpeta, "error.ini", apiPuerto: "70000", servicioPuerto: "4433");

            var (codigo, salida, errores) = PowerShellEjecutor.Ejecutar($$"""
                . '{{Path.Combine(PowerShellEjecutor.CarpetaLib, "comun.ps1")}}'
                $exe = '{{PowerShellEjecutor.DllDetectorCompilado}}'
                foreach ($ini in '{{conAviso}}', '{{conError}}') {
                    $r = Invoke-ExeMonitor -Exe $exe -Argumentos @('validar', '--respuestas', $ini, '--json')
                    [pscustomobject]@{ ini = (Split-Path $ini -Leaf); codigo = $r.Codigo; eventos = @($r.Eventos) } | ConvertTo-Json -Depth 5 -Compress
                }
                """);
            Assert.True(codigo == 0, salida + errores);
            var resultados = salida.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(l => JsonDocument.Parse(l).RootElement).ToList();
            Assert.Equal(2, resultados.Count);

            Assert.True(resultados[0].GetProperty("codigo").GetInt32() == 3, salida);
            Assert.Equal(1, resultados[1].GetProperty("codigo").GetInt32());
            foreach (var res in resultados)
            {
                var eventos = res.GetProperty("eventos").EnumerateArray().ToList();
                Assert.NotEmpty(eventos);
                foreach (var e in eventos)
                {
                    Assert.False(string.IsNullOrEmpty(e.GetProperty("paso").GetString()));
                    Assert.Contains(e.GetProperty("estado").GetString(), new[] { "inicio", "ok", "aviso", "error" });
                    Assert.NotNull(e.GetProperty("mensaje").GetString());
                }
            }
            Assert.Contains(resultados[0].GetProperty("eventos").EnumerateArray(), e => e.GetProperty("estado").GetString() == "aviso");
            Assert.Contains(resultados[1].GetProperty("eventos").EnumerateArray(), e => e.GetProperty("estado").GetString() == "error" && e.GetProperty("paso").GetString() == "general.api_puerto");
            Assert.DoesNotContain(Codigo, salida);       // el código de alta nunca sale en la salida del exe
        }
        finally
        {
            Directory.Delete(carpeta, recursive: true);
        }
    }

    [Fact]
    public void Los_scripts_de_services_solo_invocan_subcomandos_que_existen_en_el_exe_del_detector()
    {
        var invocados = new HashSet<string>();
        foreach (var nombre in new[] { "seidor-sbo-webclient-monitor-services.ps1", "seidor-sbo-webclient-monitor-services-uninstall.ps1" })
        {
            var texto = File.ReadAllText(Scripts.Single(s => Path.GetFileName(s) == nombre));
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(texto, @"@\('([a-z-]+)',\s*'--"))
            {
                invocados.Add(m.Groups[1].Value);
            }
        }
        Assert.NotEmpty(invocados);
        Assert.All(invocados, c => Assert.Contains(c, Detector.Core.Instalacion.ArgumentosComando.Comandos));
        Assert.Superset(new HashSet<string> { "init", "validar", "probar-backend", "alta", "install-service", "uninstall", "analizar-cadena" }, invocados.ToHashSet());
    }

    [Fact]
    public void Analizar_cadena_y_validar_con_json_cumplen_lo_que_espera_el_script_de_services()
    {
        Assert.True(File.Exists(PowerShellEjecutor.DllDetectorCompilado), "No está el ensamblado compilado del detector: " + PowerShellEjecutor.DllDetectorCompilado);
        var carpeta = Path.Combine(Path.GetTempPath(), "b1mon_contrato_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(carpeta);
        try
        {
            var ini = Escribir(carpeta, "ok.ini", apiPuerto: PuertosLibres.Obtener().ToString(), servicioPuerto: PuertosLibres.Obtener().ToString());
            var cadena = $"b1monitor://srv-contrato:18999?v=1&fp={new string('b', 64)}&code={Codigo}";
            var (codigo, salida, errores) = PowerShellEjecutor.Ejecutar($$"""
                . '{{Path.Combine(PowerShellEjecutor.CarpetaLib, "comun.ps1")}}'
                $exe = '{{PowerShellEjecutor.DllDetectorCompilado}}'
                $a = Invoke-ExeMonitor -Exe $exe -Argumentos @('analizar-cadena', '--cadena-stdin', '--json') -Entrada '{{cadena}}'
                $mala = Invoke-ExeMonitor -Exe $exe -Argumentos @('analizar-cadena', '--cadena-stdin', '--json') -Entrada 'hola'
                $v = Invoke-ExeMonitor -Exe $exe -Argumentos @('validar', '--respuestas', '{{ini}}', '--json')
                [pscustomobject]@{ codigo = $a.Codigo; eventos = @($a.Eventos); malo = $mala.Codigo } | ConvertTo-Json -Depth 5 -Compress
                """);
            Assert.True(codigo == 0, salida + errores);
            var j = JsonDocument.Parse(salida.Trim()).RootElement;
            Assert.Equal(0, j.GetProperty("codigo").GetInt32());
            Assert.Equal(1, j.GetProperty("malo").GetInt32());
            var ev = j.GetProperty("eventos").EnumerateArray().Single();
            Assert.Equal("cadena", ev.GetProperty("paso").GetString());
            Assert.Equal("srv-contrato", ev.GetProperty("host").GetString());
            Assert.Equal("18999", ev.GetProperty("puerto").GetString());
            Assert.Equal(new string('b', 64), ev.GetProperty("huella").GetString());
            Assert.Equal(Codigo, ev.GetProperty("codigo").GetString());
        }
        finally
        {
            Directory.Delete(carpeta, recursive: true);
        }
    }

    [Fact]
    public void Lo_que_se_pasa_por_la_entrada_estandar_llega_al_exe_aunque_PowerShell_anteponga_un_BOM()
    {
        // Regresión de C5: con la consola en UTF-8, Process.StandardInput de Windows PowerShell 5.1 antepone un BOM y el exe
        // (con la entrada en la página OEM) veía «∩╗┐b1monitor://...» y rechazaba la cadena.
        var cadena = "b1monitor://127.0.0.1:18999?v=1&fp=" + new string('a', 64) + "&code=" + Codigo;
        var (codigo, salida, errores) = PowerShellEjecutor.Ejecutar($$"""
            . '{{Path.Combine(PowerShellEjecutor.CarpetaLib, "comun.ps1")}}'
            $r = Invoke-ExeMonitor -Exe '{{PowerShellEjecutor.DllDetectorCompilado}}' -Argumentos @('analizar-cadena', '--cadena-stdin', '--json') -Entrada '{{cadena}}'
            "$($r.Codigo)|$($r.Eventos[0].host)|$($r.Eventos[0].puerto)"
            """);
        Assert.True(codigo == 0, salida + errores);
        Assert.Equal("0|127.0.0.1|18999", salida.Trim());
    }

    private static string Escribir(string carpeta, string nombre, string apiPuerto, string servicioPuerto)
    {
        var r = new Respuestas
        {
            Rol = Respuestas.Detector,
            Nombre = "contrato",
            NombreServicio = "TestSeidorContratoSinInstalar",
            RutaInstalacion = @"C:\B1MonitorTest\Contrato\Instalacion",
            RutaDatos = @"C:\B1MonitorTest\Contrato\Datos",
            RutaLogs = @"C:\B1MonitorTest\Contrato\Logs",
            ApiPuerto = apiPuerto,
            StoreMaxEvents = "5000",
            BackendHost = "127.0.0.1",
            BackendPuerto = "18999",
            BackendHuella = new string('a', 64),
            BackendCodigo = Codigo,
        };
        r.Servicios["gate"] = servicioPuerto;
        var ruta = Path.Combine(carpeta, nombre);
        File.WriteAllText(ruta, r.Escribir(), new UTF8Encoding(false));
        return ruta;
    }
}
