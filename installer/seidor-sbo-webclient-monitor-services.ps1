#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Installs the detector (Services) of Seidor B1 Web Client Monitor on the SAP B1 Web Client machine.
.DESCRIPTION
    Unattended install in ONE command:  .\seidor-sbo-webclient-monitor-services.ps1 -Backend https://server:8899
    (implies -Silencioso). With no parameters it opens a step-by-step wizard: connection (central server address, with a test button, and
    detector name), folders and services to watch (the Service Layer nodes found on this machine are ticked), install
    progress and result. It only collects values, writes
    respuestas.ini and runs B1Monitor.Detector.dll with the Microsoft-signed dotnet.exe from the package's private runtime
    (huella-backend, analizar-cadena, validar, probar-backend, init, alta, install-service): all logic and validation live in
    the assembly. There is NO .exe of our own: the detector runs as a SCHEDULED TASK at machine startup.
    By default it runs in LOG MODE: the task runs as LOCAL SERVICE, with no raw sockets, and calls are attributed from the
    Web Client perf-trace logs. With -ConSniffer it enables the SNIFFER: the task runs as SYSTEM and opens raw
    sockets to see headers and bodies of internal calls (may trigger EDR alerts). If an install already exists it refuses
    (exit code 1) and points to the uninstall script (or use -Reinstalar). It does not touch SAP or open ports.
.PARAMETER Backend
    Address of the central server: https://server[:port] (default port 8899). Implies -Silencioso. The installer reads the
    server certificate fingerprint and PINS it (trust on first use: install from a trusted network) and enrolls the
    detector with the shared key (-ClaveAlta). No connection string or fingerprint needed.
.PARAMETER ClaveAlta
    Shared enrollment key (XXXX-XXXX-XXXX). Defaults to the same one the central server installer uses, defined in
    comun.ps1; only pass it if it was changed there with -ClaveAlta.
.PARAMETER Nombre
    Name the detector shows under on the central server. Defaults to the computer name.
.PARAMETER Respuestas
    .ini file with initial values (with -Silencioso, the values to use, including backend.codigo). Missing keys take the
    default value.
.PARAMETER Silencioso
    No window: installs from the answers and exits (turned on by -Backend or -Cadena). Exit codes: 0 success, 1 nothing
    done (validation, already installed), 2 failure (rolled back; includes unreachable server or rejected enrollment key).
.PARAMETER Captura
    Builds the window, saves a PNG screenshot at that path and exits (window tests; installs nothing).
.PARAMETER Cadena
    With -Silencioso, the Backend connection string (b1monitor://...). Fills backend.host/puerto/huella/codigo. Note: it ends
    up on the command line; for automation prefer -ArchivoCadena.
.PARAMETER ArchivoCadena
    With -Silencioso, file containing the connection string (the one the Backend installer wrote with -ArchivoCadena). It is not deleted.
.PARAMETER ConSniffer
    Turns the sniffer on (capture.sniffer=true in the config): the detector opens raw sockets and the task runs as SYSTEM, which
    sees headers and bodies of internal calls but may trigger EDR alerts. Without it: log mode (LOCAL SERVICE).
.PARAMETER SinSniffer
    Obsolete, no practical effect: log mode (sniffer off) is already the default. Accepted so old scripts keep working.
.PARAMETER Reinstalar
    With -Silencioso, if an install with the same service name exists, uninstalls it first KEEPING the data (token, queue) and
    installs again. Without it, an existing install gives exit code 1 (nothing done).
#>
[CmdletBinding()]
param(
    [string]$Respuestas,
    [string]$Backend,
    [string]$ClaveAlta,
    [string]$Nombre,
    [switch]$Silencioso,
    [string]$Captura,
    [string]$Cadena,
    [string]$ArchivoCadena,
    [switch]$Reinstalar,
    [switch]$ConSniffer,
    [switch]$SinSniffer
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'comun.ps1')

$script:Producto = 'Seidor B1 Web Client Monitor: Detector'
$script:ExeNombre = 'app\B1Monitor.Detector.dll'      # ensamblado gestionado: se ejecuta con runtime\dotnet.exe (firmado por Microsoft)
$script:ElementosPaquete = @('app', 'runtime', 'branding', 'comun.ps1')
$script:ScriptPropio = 'seidor-sbo-webclient-monitor-services.ps1'
$script:ScriptDesinstalar = 'seidor-sbo-webclient-monitor-services-uninstall.ps1'
$script:IniInstalado = 'respuestas-instalacion.ini'
$script:Exe = Join-Path $PSScriptRoot $script:ExeNombre
$script:Catalogo = [ordered]@{
    gate = '4433'; auth = '9901'; tcli = '9902'; anly = '9903'; extn = '9904'; noti = '9905'; rept = '9910'
    sld = '40000'; keycloak = '40020'; licenseservice = '40002'; jobservice = '40004'; servicelayer = '50000'
}

function Get-ValoresPorDefecto {
    $pf = [Environment]::GetFolderPath('ProgramFiles')
    $pd = [Environment]::GetFolderPath('CommonApplicationData')
    $pfWeb = $pf
    return [ordered]@{
        general = [ordered]@{
            rol = 'detector'; nombre = $(if ($Nombre) { $Nombre } else { $env:COMPUTERNAME }); nombre_servicio = 'SeidorB1MonitorDetector'
            ruta_instalacion = (Join-Path $pf 'Seidor\B1WebClientMonitor\Detector')
            ruta_datos = (Join-Path $pd 'Seidor\B1WebClientMonitor\Detector')
            ruta_logs = ''      # empty: logs\ inside the data folder
            api_puerto = '8901'
            ruta_logs_webclient = (Join-Path $pfWeb 'SAP\SAP Business One Web Client\logs')
            store_max_events = ''; sniffer = '0'      # empty: 15000
        }
        backend = [ordered]@{ host = ''; puerto = '8899'; huella = ''; codigo = ''; modo = 'cadena'; inseguro = '' }
        nodos_sl = [ordered]@{ puertos = '' }
    }
}

# Nodos de Service Layer de esta maquina (solo lectura): los httpd-b1s-lb-member-500NN.conf de la instalacion de SAP y los
# puertos 50001-50010 en escucha. Devuelve los puertos ordenados (sin el 50000 del balanceador, que ya es un servicio del catalogo).
function Get-NodosServiceLayerDetectados {
    $puertos = New-Object System.Collections.Generic.SortedSet[int]
    $conf = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'SAP\SAP Business One ServerTools\ServiceLayer\Conf'
    if (Test-Path -LiteralPath $conf) {
        foreach ($f in Get-ChildItem -LiteralPath $conf -Filter 'httpd-b1s-lb-member-*.conf' -File -ErrorAction SilentlyContinue) {
            if ($f.Name -match '^httpd-b1s-lb-member-(\d+)\.conf$' -and [int]$Matches[1] -ne 50000) { [void]$puertos.Add([int]$Matches[1]) }
        }
    }
    try {
        foreach ($e in [System.Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners()) {
            if ($e.Port -ge 50001 -and $e.Port -le 50010) { [void]$puertos.Add($e.Port) }
        }
    }
    catch { }
    return @($puertos)
}

# Valores por defecto + lo que traiga el .ini de entrada. Devuelve @{ Valores; Servicios } (Servicios: nombre -> puerto).
function Get-RespuestaInicial {
    param([string]$Ruta)
    $v = Get-ValoresPorDefecto
    $servicios = [ordered]@{}
    foreach ($k in $script:Catalogo.Keys) { $servicios[$k] = $script:Catalogo[$k] }
    if ($Ruta) {
        $ini = Read-IniMonitor -Ruta $Ruta
        foreach ($sec in @($v.Keys)) {
            foreach ($k in @($v[$sec].Keys)) {
                $x = Get-IniValor $ini $sec $k
                if ($x) { $v[$sec][$k] = $x }
            }
        }
        if ($ini.Contains('servicios') -and $ini['servicios'].Count -gt 0) {
            $servicios = [ordered]@{}
            foreach ($k in $ini['servicios'].Keys) { $servicios[$k] = $ini['servicios'][$k] }
        }
    }
    # Sin nodos en el .ini se usan todos los detectados en esta maquina.
    if (-not $v.nodos_sl.puertos) { $v.nodos_sl.puertos = (Get-NodosServiceLayerDetectados) -join ',' }
    if ($ConSniffer) { $v.general.sniffer = '1' }
    if ($SinSniffer) { $v.general.sniffer = '0' }
    return [pscustomobject]@{ Valores = $v; Servicios = $servicios }
}

function ConvertTo-SeccionesIni {
    param($Inicial)
    $s = $Inicial.Valores
    $s['servicios'] = $Inicial.Servicios
    return $s
}

function Test-DatosPrevios {
    param([string]$RutaDatos)
    if (-not $RutaDatos) { return $false }
    foreach ($f in 'detector.token', 'config.json', 'detector.sqlite') {
        if (Test-Path -LiteralPath (Join-Path $RutaDatos $f)) { return $true }
    }
    return $false
}

# Ejecuta la instalacion completa con las respuestas ya escritas en $Ini. Devuelve el codigo (0 correcto, 1 nada hecho, 2 fallo).
function Invoke-InstalacionDetector {
    param([string]$Ini, [scriptblock]$Pinta)
    $r = Read-IniMonitor -Ruta $Ini
    $rutaInst = Get-IniValor $r 'general' 'ruta_instalacion'
    $rutaDatos = Get-IniValor $r 'general' 'ruta_datos'
    $exe = $script:Exe
    $datosPrevios = Test-DatosPrevios $rutaDatos
    $tokenPrevio = Test-Path -LiteralPath (Join-Path $rutaDatos 'detector.token')

    $res = Invoke-ExeMonitor -Exe $exe -Argumentos @('init', '--respuestas', $Ini, '--json') -AlEvento $Pinta
    if ($res.Codigo -eq 1) { return 1 }
    $altaHecha = $false
    $copiado = $false
    try {
        if ($res.Codigo -ne 0 -and $res.Codigo -ne 3) { throw 'Setup failed.' }
        # Con token guardado no se gasta otro codigo, asi que no hay nada que probar: se reutiliza.
        if (-not $tokenPrevio) {
            $res = Invoke-ExeMonitor -Exe $exe -Argumentos @('probar-backend', '--respuestas', $Ini, '--json') -AlEvento $Pinta
            if ($res.Codigo -ne 0 -and $res.Codigo -ne 3) {
                & $Pinta ([pscustomobject]@{ paso = 'instalacion'; estado = 'error'; mensaje = 'The central server rejected the connection or the key. Nothing was installed.' })
                $script:ProbarFallo = $true
                throw 'Connection test failed.'
            }
        }
        & $Pinta ([pscustomobject]@{ paso = 'copia'; estado = 'inicio'; mensaje = "Copying files to $rutaInst." })
        New-Item -ItemType Directory -Path $rutaInst -Force | Out-Null
        $copiado = $true
        Copy-ElementosPaquete -Origen $PSScriptRoot -Destino $rutaInst -Elementos ($script:ElementosPaquete + @($script:ScriptDesinstalar))
        # El ini instalado (para desinstalar) no lleva la clave de alta: ya no hace falta y no se deja en disco.
        $sinCodigo = Read-IniMonitor -Ruta $Ini
        if ($sinCodigo.Contains('backend')) { $sinCodigo['backend'].Remove('codigo') }
        Write-IniMonitor -Ruta (Join-Path $rutaInst $script:IniInstalado) -Secciones $sinCodigo
        & $Pinta ([pscustomobject]@{ paso = 'copia'; estado = 'ok'; mensaje = 'Files copied.' })

        $exeInst = Join-Path $rutaInst $script:ExeNombre
        $res = Invoke-ExeMonitor -Exe $exeInst -Argumentos @('alta', '--respuestas', $Ini, '--json') -AlEvento $Pinta
        if ($res.Codigo -ne 0 -and $res.Codigo -ne 3) { throw 'Registration with the central server failed.' }
        $altaHecha = $true
        $res = Invoke-ExeMonitor -Exe $exeInst -Argumentos @('install-service', '--respuestas', $Ini, '--json') -AlEvento $Pinta
        if ($res.Codigo -ne 0 -and $res.Codigo -ne 3) { throw 'Service install failed.' }
        return 0
    }
    catch {
        if (-not $script:ProbarFallo) {
            & $Pinta ([pscustomobject]@{ paso = 'instalacion'; estado = 'error'; mensaje = "$($_.Exception.Message) Undoing the install." })
        }
        $script:ProbarFallo = $false
        $exeLimpieza = if ($copiado -and (Test-Path -LiteralPath (Join-Path $rutaInst $script:ExeNombre))) { Join-Path $rutaInst $script:ExeNombre } else { $exe }
        # Solo se borran los datos si los creo esta instalacion; si ya existian (o el alta ya se hizo) se conservan.
        $purgar = (-not $altaHecha) -and (-not $datosPrevios)
        $arg = @('uninstall', '--respuestas', $Ini, '--json') + $(if ($purgar) { @('--purge') } else { @() })
        [void](Invoke-ExeMonitor -Exe $exeLimpieza -Argumentos $arg -AlEvento $Pinta)
        if ($copiado) {
            foreach ($e in ($script:ElementosPaquete + @($script:ScriptDesinstalar, $script:IniInstalado))) {
                Remove-Item -LiteralPath (Join-Path $rutaInst $e) -Recurse -Force -ErrorAction SilentlyContinue
            }
            Remove-CarpetaVacia $rutaInst
        }
        return 2
    }
}

# ---------------------------------------------------------------- modo sin ventana

# -Reinstalar: si hay una instalacion previa (ini instalado en la carpeta de instalacion), la quita conservando los datos.
function Invoke-ReinstalarPrevio {
    param($Valores)
    $dir = $Valores.general.ruta_instalacion
    $iniPrevio = Join-Path $dir $script:IniInstalado
    $desinst = Join-Path $dir $script:ScriptDesinstalar
    $hay = (Test-Path -LiteralPath $iniPrevio) -or (Test-TareaProgramada $Valores.general.nombre_servicio)
    if (-not $hay) { return 0 }
    if (-not (Test-Path -LiteralPath $desinst)) { $desinst = Join-Path $PSScriptRoot $script:ScriptDesinstalar }
    Write-EventoPaso ([pscustomobject]@{ paso = 'reinstalar'; estado = 'inicio'; mensaje = 'Found an existing install. Removing it and keeping the data.' })
    $args2 = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$desinst`"", '-Silencioso')
    if (Test-Path -LiteralPath $iniPrevio) { $args2 += @('-Respuestas', "`"$iniPrevio`"") }
    $p = Start-Process -FilePath (Join-Path $PSHOME 'powershell.exe') -ArgumentList $args2 -Wait -PassThru -NoNewWindow
    if ($p.ExitCode -ne 0) {
        Write-EventoPaso ([pscustomobject]@{ paso = 'reinstalar'; estado = 'error'; mensaje = "Uninstalling the previous version failed (code $($p.ExitCode))." })
        return 2
    }
    return 0
}

function Invoke-ModoSilencioso {
    $temp = New-DirectorioTemporalMonitor
    try {
        $ini = Join-Path $temp 'respuestas.ini'
        $origen = $Respuestas
        $previa = $null
        if ($Reinstalar) {
            $previa = Get-CarpetaInstalada (Get-RespuestaInicial -Ruta $Respuestas).Valores.general.nombre_servicio
            if (-not $origen -and $previa -and (Test-Path -LiteralPath (Join-Path $previa $script:IniInstalado))) { $origen = Join-Path $previa $script:IniInstalado }
        }
        $inicial = Get-RespuestaInicial -Ruta $origen
        if ($Nombre) { $inicial.Valores.general.nombre = $Nombre }
        # el ini instalado no guarda la clave de alta
        if ($Reinstalar -and -not $inicial.Valores.backend.codigo) { $inicial.Valores.backend.codigo = $(if ($ClaveAlta) { $ClaveAlta } else { $script:ClaveAltaPorDefecto }) }
        $texto = $Cadena
        if (-not $texto -and $ArchivoCadena) {
            if (-not (Test-Path -LiteralPath $ArchivoCadena)) { Write-EventoPaso ([pscustomobject]@{ paso = 'cadena'; estado = 'error'; mensaje = "-ArchivoCadena file not found: $ArchivoCadena" }); return 1 }
            $texto = ([System.IO.File]::ReadAllText($ArchivoCadena, [System.Text.Encoding]::UTF8)).Trim().TrimStart([char]0xFEFF)
        }
        if ($Backend -and -not $texto) {
            # Instalacion simple: la direccion del servidor central basta. La huella se lee del propio servidor y se fija (TOFU).
            $h = Invoke-ExeMonitor -Exe $script:Exe -Argumentos @('huella-backend', '--url', $Backend, '--json')
            $ev = @($h.Eventos | Where-Object { $_.paso -eq 'backend' }) | Select-Object -First 1
            if ($h.Codigo -ne 0 -or -not $ev -or $ev.estado -ne 'ok') {
                Write-EventoPaso ([pscustomobject]@{ paso = 'backend'; estado = 'error'; mensaje = $(if ($ev) { $ev.mensaje } else { "Could not read the certificate of $Backend." }) })
                return $(if ($h.Codigo -eq 1) { 1 } else { 2 })
            }
            Write-EventoPaso $ev
            $inicial.Valores.backend.host = [string]$ev.host; $inicial.Valores.backend.puerto = [string]$ev.puerto
            $inicial.Valores.backend.huella = [string]$ev.huella
            $inicial.Valores.backend.codigo = $(if ($ClaveAlta) { $ClaveAlta } else { $script:ClaveAltaPorDefecto })
        }
        if ($texto) {
            $a = Invoke-ExeMonitor -Exe $script:Exe -Argumentos @('analizar-cadena', '--cadena-stdin', '--json') -Entrada $texto
            $ev = @($a.Eventos | Where-Object { $_.paso -eq 'cadena' }) | Select-Object -First 1
            if ($a.Codigo -ne 0 -or -not $ev) {
                Write-EventoPaso ([pscustomobject]@{ paso = 'cadena'; estado = 'error'; mensaje = $(if ($ev) { $ev.mensaje } else { 'Could not parse the connection string.' }) })
                return 1
            }
            $inicial.Valores.backend.host = [string]$ev.host; $inicial.Valores.backend.puerto = [string]$ev.puerto
            $inicial.Valores.backend.huella = [string]$ev.huella; $inicial.Valores.backend.codigo = [string]$ev.codigo
        }
        if ($Reinstalar) {
            if (-not $inicial.Valores.backend.host) {
                Write-EventoPaso ([pscustomobject]@{ paso = 'reinstalar'; estado = 'error'; mensaje = 'No central server address: pass -Backend. Nothing was changed.' })
                return 1
            }
            Write-IniMonitor -Ruta $ini -Secciones (ConvertTo-SeccionesIni $inicial)
            if (-not (Test-AntesDeReinstalar -Exe $script:Exe -Ini $ini)) { return 1 }
            $antes = (Get-RespuestaInicial -Ruta $origen).Valores
            if ($previa) { $antes.general.ruta_instalacion = $previa }
            $rc = Invoke-ReinstalarPrevio -Valores $antes
            if ($rc -ne 0) { return $rc }
        }
        Write-IniMonitor -Ruta $ini -Secciones (ConvertTo-SeccionesIni $inicial)
        return (Invoke-InstalacionDetector -Ini $ini -Pinta { param($e) Write-EventoPaso $e })
    }
    finally { Remove-DirectorioTemporalMonitor $temp }
}

# ---------------------------------------------------------------- ventana (asistente: Connection -> Services -> Installing -> Result)

# Lee la rejilla: servicios -> puerto, y los nodos de Service Layer marcados.
function Get-SeleccionVentana {
    $servicios = [ordered]@{}
    $nodos = New-Object System.Collections.ArrayList
    foreach ($fila in $script:grid.Rows) {
        if ($fila.IsNewRow -or $fila.Cells['usar'].Value -ne $true) { continue }
        if ($fila.Tag -eq 'nodo') { [void]$nodos.Add(([string]$fila.Cells['puerto'].Value).Trim()) }
        else { $servicios[[string]$fila.Cells['servicio'].Value] = ([string]$fila.Cells['puerto'].Value).Trim() }
    }
    return [pscustomobject]@{ Servicios = $servicios; Nodos = ($nodos -join ',') }
}

function Write-RespuestasVentana {
    $c = $script:c
    $s = (Get-RespuestaInicial -Ruta $Respuestas).Valores
    $s.general.nombre = $c.nombre.Text.Trim()
    $s.general.ruta_instalacion = $c.inst.Text.Trim(); $s.general.ruta_datos = $c.datos.Text.Trim()
    $s.general.api_puerto = $c.api.Text.Trim(); $s.general.ruta_logs_webclient = $c.web.Text.Trim()
    $direccion = ConvertFrom-DireccionBackend $c.direccion.Text
    $s.backend.host = $direccion.Host; $s.backend.puerto = $direccion.Puerto; $s.backend.huella = $script:Huella
    $s.backend.codigo = $script:Codigo
    if ($ConSniffer) { $s.general.sniffer = '1' }
    $sel = Get-SeleccionVentana
    $s.nodos_sl.puertos = $sel.Nodos
    $s['servicios'] = $sel.Servicios
    # un fichero por llamada: la ventana sigue viva mientras el exe lee el anterior
    $ruta = Join-Path $script:temp "respuestas-$([guid]::NewGuid().ToString('N')).ini"
    Write-IniMonitor -Ruta $ruta -Secciones $s
    return $ruta
}

# Una llamada a "validar" del exe y pintado de sus hallazgos. Habilita el boton principal del paso actual y devuelve si se puede seguir:
# Connection exige la conexion probada y un nombre valido; Services, que no haya ningun error.
function Invoke-ValidacionVentana {
    $paso = $script:Asistente.Indice
    if ($script:Instalando -or $paso -ge $script:Asistente.Datos) { return $false }
    $ruta = Write-RespuestasVentana
    $res = Invoke-ExeMonitor -Exe $script:ExeValidacion -Argumentos @('validar', '--respuestas', $ruta, '--json')
    if ($script:Instalando -or $paso -ne $script:Asistente.Indice) { return $false }
    $r = Update-EstadosValidacion -Eventos $res.Eventos -Etiquetas $script:est -Tema $script:tema
    foreach ($fila in $script:grid.Rows) {
        $campo = $(if ($fila.Tag -eq 'nodo') { "nodos_sl.$($fila.Cells['puerto'].Value)" } else { "servicios.$($fila.Cells['servicio'].Value)" })
        # el mismo puerto puede traer un "ok" (numero valido) y un aviso (nadie escucha): manda lo peor
        $ev = @($r.Sueltos | Where-Object { $_.paso -eq $campo } | Sort-Object { @('error', 'aviso', 'ok').IndexOf([string]$_.estado) }) | Select-Object -First 1
        $usada = ($fila.Cells['usar'].Value -eq $true)
        $fila.Cells['estado'].Value = $(if (-not ($usada -and $ev)) { '' } elseif ($ev.estado -eq 'ok') { "$([char]0x2714) Listening" } else { $ev.mensaje })
        if ($ev) { $fila.Cells['estado'].Style.ForeColor = Get-ColorNivel $script:tema $ev.estado }
    }
    # que la direccion este bien escrita no dice que conecte: eso lo dice "Test connection"
    if ($script:est['backend.host'].Tag -eq 'ok') { $script:est['backend.host'].Text = '' }
    $instalado = @($r.Sueltos | Where-Object { $_.paso -eq 'instalacion' -and $_.estado -eq 'error' })
    $otros = @($r.Sueltos | Where-Object { $_.paso -notlike 'servicios.*' -and $_.paso -notlike 'nodos_sl.*' -and $_.estado -ne 'ok' })
    $script:v.Aviso.Text = if ($otros.Count -gt 0) { ($otros | ForEach-Object { $_.mensaje }) -join ' ' } else { '' }
    if ($paso -eq 0) {
        $correcto = ($script:ConexionOk -and $instalado.Count -eq 0 -and $script:est['general.nombre'].Tag -ne 'error')
        if (-not $script:ConexionOk -and -not $script:v.Aviso.Text) { $script:v.Aviso.Text = 'Test the connection to continue.' }
    }
    else {
        $erroresGrid = @($r.Sueltos | Where-Object { $_.estado -eq 'error' }).Count
        $marcadas = @($script:grid.Rows | Where-Object { $_.Cells['usar'].Value -eq $true })
        foreach ($fila in @($marcadas | Where-Object { -not ([string]$_.Cells['puerto'].Value).Trim() })) {
            $fila.Cells['estado'].Value = 'Enter a port or untick the service.'
            $fila.Cells['estado'].Style.ForeColor = Get-ColorNivel $script:tema 'error'
            $erroresGrid++
        }
        if ($marcadas.Count -eq 0) { $erroresGrid++; $script:v.Aviso.Text = 'Tick at least one service.' }
        $correcto = ($res.Codigo -ne 1 -and $r.Errores -eq 0 -and $erroresGrid -eq 0)
    }
    $script:v.BotonPrincipal.Enabled = $correcto
    return $correcto
}

# La direccion cambio: la huella leida y la prueba anterior ya no valen.
function Reset-ConexionVentana {
    $script:ConexionOk = $false; $script:Huella = ''
    $script:resultadoPrueba.Text = ''
    $script:v.BotonPrincipal.Enabled = $false
}

# "Test connection": lee la huella del certificado (confianza en el primer uso: apreton TLS, no envia datos) y comprueba con
# "probar-backend" que el servidor responde y acepta la clave. El resultado se ve debajo del boton.
function Invoke-ProbarDesdeVentana {
    if (-not $script:btnProbar.Enabled) { return }
    $et = $script:resultadoPrueba
    $direccion = ConvertFrom-DireccionBackend $script:c.direccion.Text
    Reset-ConexionVentana
    if (-not $direccion.Host) {
        $et.ForeColor = Get-ColorNivel $script:tema 'error'
        $et.Text = "$([char]0x2718) Enter the central server address first."
        return
    }
    $script:btnProbar.Enabled = $false; $script:c.direccion.ReadOnly = $true
    $et.ForeColor = $script:tema.Texto
    $et.Text = "Testing $($direccion.Host):$($direccion.Puerto)..."
    $lineas = New-Object System.Collections.ArrayList
    $ok = $false
    try {
        $h = Invoke-ExeMonitor -Exe $script:ExeValidacion -Argumentos @('huella-backend', '--url', "https://$($direccion.Host):$($direccion.Puerto)", '--json')
        $ev = @($h.Eventos | Where-Object { $_.paso -eq 'backend' }) | Select-Object -First 1
        if ($h.Codigo -eq 0 -and $ev -and $ev.estado -eq 'ok') {
            $script:Huella = [string]$ev.huella
            $ruta = Write-RespuestasVentana
            $res = Invoke-ExeMonitor -Exe $script:ExeValidacion -Argumentos @('probar-backend', '--respuestas', $ruta, '--json')
            $ok = ($res.Codigo -eq 0 -or $res.Codigo -eq 3)
            foreach ($e in @($res.Eventos | Where-Object { $_.estado -ne 'inicio' })) {
                $marca = switch ($e.estado) { 'ok' { [char]0x2714 } 'aviso' { '!' } default { [char]0x2718 } }
                [void]$lineas.Add("$marca $($e.mensaje)")
            }
        }
        else {
            [void]$lineas.Add("$([char]0x2718) $(if ($ev) { $ev.mensaje } elseif ($h.Eventos.Count) { $h.Eventos[0].mensaje } else { 'Could not reach the central server.' })")
        }
    }
    finally { $script:btnProbar.Enabled = $true; $script:c.direccion.ReadOnly = $false }
    $script:ConexionOk = $ok
    $et.ForeColor = Get-ColorNivel $script:tema $(if ($ok) { 'ok' } else { 'error' })
    $et.Text = (@($(if ($ok) { 'Connection OK' } else { 'Connection failed' })) + $lineas) -join "`r`n"
    [void](Invoke-ValidacionVentana)
}

function Invoke-InstalarDesdeVentana {
    # se vuelve a validar con lo que hay ahora: pudo cambiar un campo despues de la ultima validacion
    $script:v.BotonPrincipal.Enabled = $false
    if (-not (Invoke-ValidacionVentana)) { return }
    if ($script:v.Form.DialogResult -eq 'Cancel') { return }   # cerro la ventana mientras se comprobaba
    $ruta = Write-RespuestasVentana
    # sin GetNewClosure: un cierre no veria $ClaveAlta ni $script:ClaveAltaPorDefecto (la clave llegaba vacia)
    Invoke-InstalacionAsistente -Accion {
        param($pinta)
        $codigo = Invoke-InstalacionDetector -Ini $ruta -Pinta $pinta
        if ($codigo -eq 0) {
            return @{ Correcto = $true; Titulo = 'Detector installed'; Detalle = 'The detector is running and sends events to the central server.' }
        }
        return @{ Correcto = $false; Titulo = 'Installation failed'
            Detalle = $(if ($codigo -eq 1) { 'Nothing was installed.' } else { 'The install was undone.' }) + ' Press Back to fix the settings and try again.' }
    }
}

function Show-VentanaInstalador {
    $v = New-VentanaMonitor -Titulo "Install - $script:Producto" -Producto $script:Producto -CarpetaMarca (Join-Path $PSScriptRoot 'branding') -TextoBoton 'Next >'
    $tema = $v.Tema
    $ini0 = Get-RespuestaInicial -Ruta $Respuestas
    $val = $ini0.Valores
    $temp = New-DirectorioTemporalMonitor
    $script:ExeValidacion = Copy-ExeATemporal -Exe $script:Exe -Temporal $temp
    # La clave de alta compartida va por defecto: la persona no la escribe.
    $script:Codigo = $(if ($val.backend.codigo) { [string]$val.backend.codigo } elseif ($ClaveAlta) { $ClaveAlta } else { $script:ClaveAltaPorDefecto })
    $script:Huella = ''; $script:ConexionOk = $false
    $c = @{}
    $est = @{}

    # Paso 1: conexion. La direccion se pega tal cual la copia el instalador del servidor central (nombre:puerto).
    $tabla = New-TablaFormulario
    $c.direccion = New-Object System.Windows.Forms.TextBox
    if ($val.backend.host) { $c.direccion.Text = "$($val.backend.host):$($val.backend.puerto)" }
    $est['backend.host'] = Add-FilaFormulario $tabla 'Central server address' $c.direccion $tema 'Paste the address shown at the end of the central server install.'
    $est['backend.puerto'] = $est['backend.host']
    $pista = New-Object System.Windows.Forms.Label
    $pista.Text = "Paste what the central server installer gave you, for example SERVER:8899."; $pista.AutoSize = $true
    $pista.ForeColor = [System.Drawing.SystemColors]::GrayText
    [void](Add-FilaFormulario $tabla '' $pista $tema)
    $c.nombre = New-Object System.Windows.Forms.TextBox; $c.nombre.Text = $val.general.nombre
    $est['general.nombre'] = Add-FilaFormulario $tabla 'Name of this detector' $c.nombre $tema 'Name shown for this machine on the central server.'
    $btnProbar = New-Boton 'Test connection' 'botonProbar' $tema -Principal
    $btnProbar.Width = 170
    [void](Add-FilaFormulario $tabla '' $btnProbar $tema)
    $btnProbar.Anchor = 'Left'
    $resultado = New-Object System.Windows.Forms.Label
    $resultado.Name = 'resultadoPrueba'; $resultado.AutoSize = $true; $resultado.Anchor = 'Left,Right'
    [void](Add-FilaFormulario $tabla '' $resultado $tema)
    $pagina1 = New-PaginaAsistente $v
    $pagina1.Controls.Add($tabla)

    # Paso 2: carpetas y servicios.
    $carpetas = New-TablaFormulario
    $c.web = New-CampoRuta $val.general.ruta_logs_webclient
    $est['general.ruta_logs_webclient'] = Add-FilaFormulario $carpetas 'Web Client logs folder' $c.web.Tag $tema
    $c.inst = New-CampoRuta $val.general.ruta_instalacion
    $est['general.ruta_instalacion'] = Add-FilaFormulario $carpetas 'Install folder' $c.inst.Tag $tema 'Application files only.'
    $c.datos = New-CampoRuta $val.general.ruta_datos
    $est['general.ruta_datos'] = Add-FilaFormulario $carpetas 'Data folder (can grow large)' $c.datos.Tag $tema 'Configuration, token and logs.'
    $c.api = New-Object System.Windows.Forms.TextBox; $c.api.Text = $val.general.api_puerto
    $est['general.api_puerto'] = Add-FilaFormulario $carpetas 'Local API port' $c.api $tema 'Only this machine can connect to it.'
    foreach ($k in 'general.ruta_logs', 'general.store_max_events', 'general.nombre_servicio', 'backend.codigo', 'backend.huella') { $est[$k] = New-Object System.Windows.Forms.Label }

    $grid = New-Object System.Windows.Forms.DataGridView
    $grid.Dock = 'Fill'; $grid.BackgroundColor = $tema.Fondo; $grid.BorderStyle = 'FixedSingle'
    $grid.AllowUserToAddRows = $false; $grid.AllowUserToDeleteRows = $false; $grid.AllowUserToResizeRows = $false; $grid.RowHeadersVisible = $false
    $grid.AutoSizeColumnsMode = 'Fill'; $grid.SelectionMode = 'FullRowSelect'
    $grid.DefaultCellStyle.SelectionBackColor = [System.Drawing.ColorTranslator]::FromHtml('#DCEBF7')
    $grid.DefaultCellStyle.SelectionForeColor = $tema.Texto
    $colUsar = New-Object System.Windows.Forms.DataGridViewCheckBoxColumn
    $colUsar.Name = 'usar'; $colUsar.HeaderText = 'Watch'; $colUsar.FillWeight = 12
    $colServicio = New-Object System.Windows.Forms.DataGridViewTextBoxColumn
    $colServicio.Name = 'servicio'; $colServicio.HeaderText = 'Service'; $colServicio.ReadOnly = $true; $colServicio.FillWeight = 28
    $colPuerto = New-Object System.Windows.Forms.DataGridViewTextBoxColumn
    $colPuerto.Name = 'puerto'; $colPuerto.HeaderText = 'Port'; $colPuerto.FillWeight = 14
    $colEstado = New-Object System.Windows.Forms.DataGridViewTextBoxColumn
    $colEstado.Name = 'estado'; $colEstado.HeaderText = 'Check'; $colEstado.ReadOnly = $true; $colEstado.FillWeight = 46
    [void]$grid.Columns.AddRange([System.Windows.Forms.DataGridViewColumn[]]@($colUsar, $colServicio, $colPuerto, $colEstado))
    $nombres = @($script:Catalogo.Keys) + @($ini0.Servicios.Keys | Where-Object { -not $script:Catalogo.Contains($_) })
    foreach ($n in $nombres) {
        $activo = $ini0.Servicios.Contains($n)
        $puerto = if ($activo) { $ini0.Servicios[$n] } else { $script:Catalogo[$n] }
        [void]$grid.Rows.Add($activo, $n, $puerto, '')
    }
    # Un renglon por nodo de Service Layer: los detectados en esta maquina y los que traiga el .ini; marcados los del .ini (o todos).
    $marcados = @(([string]$val.nodos_sl.puertos).Split(',') | Where-Object { $_ })
    $nodos = @(@(Get-NodosServiceLayerDetectados) + @($marcados | ForEach-Object { [int]$_ }) | Sort-Object -Unique)
    foreach ($p in $nodos) {
        $i = $grid.Rows.Add(($marcados -contains [string]$p), 'Service Layer node', [string]$p, '')
        $grid.Rows[$i].Tag = 'nodo'
        $grid.Rows[$i].Cells['puerto'].ReadOnly = $true
    }
    $lblServicios = New-Object System.Windows.Forms.Label
    $lblServicios.Text = "Services to watch. Service Layer nodes found on this machine: $($nodos.Count)."
    $lblServicios.Dock = 'Top'; $lblServicios.Height = 26; $lblServicios.TextAlign = 'BottomLeft'
    $pagina2 = New-PaginaAsistente $v -AltoMinimo 480
    # el que rellena se anade primero (se acopla el ultimo)
    $pagina2.Controls.Add($grid)
    $pagina2.Controls.Add($lblServicios)
    $pagina2.Controls.Add($carpetas)

    Initialize-Asistente $v @(
        @{ Nombre = 'Connection'; Panel = $pagina1; Boton = 'Next >' }
        @{ Nombre = 'Folders and services'; Panel = $pagina2; Boton = 'Install' }
    )

    # Los manejadores son bloques normales (no cierres): leen el estado de la ventana de variables del script.
    $script:c = $c; $script:est = $est; $script:v = $v; $script:temp = $temp; $script:tema = $tema
    $script:grid = $grid; $script:btnProbar = $btnProbar; $script:resultadoPrueba = $resultado

    $script:Temporizador = New-TemporizadorValidacion -Accion { [void](Invoke-ValidacionVentana) }
    foreach ($k in 'direccion', 'nombre', 'api', 'web', 'inst', 'datos') { Register-ValidacionCampo $c[$k] $script:Temporizador }
    $c.direccion.Add_TextChanged({ Reset-ConexionVentana })
    # Intro en la direccion o el nombre = Test connection
    foreach ($k in 'direccion', 'nombre') {
        $c[$k].Add_KeyDown({ param($s, $e) if ($e.KeyCode -eq 'Return') { $e.SuppressKeyPress = $true; Invoke-ProbarDesdeVentana } })
    }
    $grid.Add_CurrentCellDirtyStateChanged({ if ($script:grid.IsCurrentCellDirty) { [void]$script:grid.CommitEdit('CurrentCellChange') } })
    $grid.Add_CellValueChanged({ param($s, $e) if ($s.Columns[$e.ColumnIndex].Name -ne 'estado') { $script:Temporizador.Stop(); $script:Temporizador.Start() } })
    $btnProbar.Add_Click({ Invoke-ProbarDesdeVentana })
    $v.BotonPrincipal.Add_Click({
        switch ($script:Asistente.Indice) {
            0 { Show-PasoAsistente 1; [void](Invoke-ValidacionVentana) }
            1 { Invoke-InstalarDesdeVentana }
            default { Show-PasoAsistente ($script:Asistente.Indice + 1) }
        }
    })
    $v.BotonAtras.Add_Click({
        Show-PasoAsistente $(if ($script:Asistente.Indice -eq 1) { 0 } else { 1 })
        [void](Invoke-ValidacionVentana)
    })

    $script:VentanaActiva = $true
    $script:Instalando = $false
    Show-PasoAsistente 0
    try {
        if ($Captura) {
            if ($c.direccion.Text) { Invoke-ProbarDesdeVentana } else { [void](Invoke-ValidacionVentana) }
            Save-CapturaVentana $v $Captura
            return 0
        }
        # el primer arranque del runtime tarda unos segundos: que se vea que esta comprobando
        $v.Form.Add_Shown({ $script:v.Aviso.Text = 'Checking...'; [void](Invoke-ValidacionVentana) })
        [void]$v.Form.ShowDialog()
        return 0
    }
    finally {
        $script:VentanaActiva = $false
        $v.Form.Dispose()
        Remove-DirectorioTemporalMonitor $temp
    }
}

if (-not (Test-Path -LiteralPath $script:Exe)) {
    # Desde un clon del repositorio no hay app\ ni runtime\: se compila y se vuelve a lanzar desde el paquete montado.
    $rc = Invoke-DesdeClon -Rol 'detector' -Script $script:ScriptPropio -Scripts @($script:ScriptPropio, $script:ScriptDesinstalar) -Parametros $PSBoundParameters
    if ($null -ne $rc) { exit $rc }
    Write-Error "$script:Exe not found. Run this script from the unzipped package or from a clone of the repository."
    exit 2
}
$script:ProbarFallo = $false
if ($Silencioso -or $Reinstalar -or $Backend -or $Cadena -or $ArchivoCadena) { exit (Invoke-ModoSilencioso) }
exit (Show-VentanaInstalador)
