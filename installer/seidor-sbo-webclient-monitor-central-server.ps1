#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Installs the central server (Backend) of Seidor B1 Web Client Monitor.
.DESCRIPTION
    Unattended install in ONE command:  .\seidor-sbo-webclient-monitor-central-server.ps1 -Silencioso   (defaults: port 8899,
    self-signed certificate, 30-day retention, shared UAT enrollment key). With no parameters it opens a
    step-by-step wizard (settings, install progress, result). It only collects values, writes respuestas.ini and runs B1Monitor.Backend.dll with the
    Microsoft-signed dotnet.exe from the package's private runtime (validar, init, install-service, cadena): all
    logic and validation live in the assembly. There is NO .exe of our own: the central server runs as a SCHEDULED TASK at
    machine startup (account NT AUTHORITY\LOCAL SERVICE, no administrator rights).
    If an install already exists it refuses (exit code 1) and points to the uninstall script (or use -Reinstalar).
.PARAMETER Respuestas
    .ini file with initial values (with -Silencioso, the values to use). Missing keys take the default value.
.PARAMETER Silencioso
    No window: installs from the answers and exits. Exit codes: 0 success, 1 nothing done (validation or already installed), 2 failure (rolled back).
.PARAMETER ClaveAlta
    SHARED enrollment key (XXXX-XXXX-XXXX): fixed, reusable, never expires; detectors present it when they install. Defaults
    to the one defined in comun.ps1 (the same one the detector installer uses). Changing it here means passing the same one
    when installing each detector. No I, L, O or U.
.PARAMETER ArchivoCadena
    With -Silencioso, writes the connection string here instead of printing it to the console.
.PARAMETER Captura
    Builds the window, saves a PNG screenshot at that path and exits (window tests; installs nothing).
.PARAMETER Reinstalar
    With -Silencioso, if an install with the same service name exists, uninstalls it first KEEPING the data (DB, settings,
    certificate: the fingerprint does not change) and installs again. Without it, an existing install gives exit code 1 (nothing done).
#>
[CmdletBinding()]
param(
    [string]$Respuestas,
    [switch]$Silencioso,
    [string]$ArchivoCadena,
    [string]$ClaveAlta,
    [string]$Captura,
    [switch]$Reinstalar
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'comun.ps1')

$script:Producto = 'Seidor B1 Web Client Monitor: Central server'
$script:ExeNombre = 'app\B1Monitor.Backend.dll'      # ensamblado gestionado: se ejecuta con runtime\dotnet.exe (firmado por Microsoft)
$script:ElementosPaquete = @('app', 'runtime', 'branding', 'comun.ps1')
$script:ScriptPropio = 'seidor-sbo-webclient-monitor-central-server.ps1'
$script:ScriptDesinstalar = 'seidor-sbo-webclient-monitor-central-server-uninstall.ps1'
$script:IniInstalado = 'respuestas-instalacion.ini'
$script:Exe = Join-Path $PSScriptRoot $script:ExeNombre

function Get-ValoresPorDefecto {
    $pf = [Environment]::GetFolderPath('ProgramFiles')
    $pd = [Environment]::GetFolderPath('CommonApplicationData')
    return [ordered]@{
        general = [ordered]@{
            rol = 'backend'; nombre_servicio = 'SeidorB1MonitorBackend'
            ruta_instalacion = (Join-Path $pf 'Seidor\B1WebClientMonitor\ServidorCentral')
            ruta_datos = (Join-Path $pd 'Seidor\B1WebClientMonitor\ServidorCentral')
            ruta_logs = ''      # empty: logs\ inside the data folder
        }
        servidor = [ordered]@{
            puerto = '8899'; certificado = 'autofirmado'; ruta_pfx = ''; retencion_dias = '30'; host_publico = $env:COMPUTERNAME
        }
    }
}

# Valores por defecto + lo que traiga el .ini de entrada (si lo hay).
function Get-RespuestaInicial {
    param([string]$Ruta)
    $v = Get-ValoresPorDefecto
    if ($Ruta) {
        $ini = Read-IniMonitor -Ruta $Ruta
        foreach ($sec in @($v.Keys)) {
            foreach ($k in @($v[$sec].Keys)) {
                $x = Get-IniValor $ini $sec $k
                if ($x) { $v[$sec][$k] = $x }
            }
        }
    }
    # el certificado es siempre autofirmado: lo que diga el .ini sobre un .pfx se ignora
    $v.servidor.certificado = 'autofirmado'; $v.servidor.ruta_pfx = ''
    return $v
}

# Ejecuta la instalacion completa con las respuestas ya escritas en $Ini. Devuelve @{ Codigo; Cadena }.
function Invoke-InstalacionBackend {
    param([string]$Ini, [scriptblock]$Pinta, [string]$Clave = $script:ClaveAltaPorDefecto)
    $r = Read-IniMonitor -Ruta $Ini
    $rutaInst = Get-IniValor $r 'general' 'ruta_instalacion'
    $rutaDatos = Get-IniValor $r 'general' 'ruta_datos'
    $exe = $script:Exe

    $res = Invoke-ExeMonitor -Exe $exe -Argumentos @('init', '--respuestas', $Ini, '--json') -AlEvento $Pinta
    if ($res.Codigo -eq 1) { return [pscustomobject]@{ Codigo = 1; Cadena = $null } }
    $datosPrevios = $false
    try {
        if ($res.Codigo -ne 0 -and $res.Codigo -ne 3) { throw 'Setup failed.' }
        & $Pinta ([pscustomobject]@{ paso = 'copia'; estado = 'inicio'; mensaje = "Copying files to $rutaInst." })
        Copy-ElementosPaquete -Origen $PSScriptRoot -Destino $rutaInst -Elementos ($script:ElementosPaquete + @($script:ScriptDesinstalar))
        Copy-Item -LiteralPath $Ini -Destination (Join-Path $rutaInst $script:IniInstalado) -Force
        & $Pinta ([pscustomobject]@{ paso = 'copia'; estado = 'ok'; mensaje = 'Files copied.' })

        $exeInst = Join-Path $rutaInst $script:ExeNombre
        $res = Invoke-ExeMonitor -Exe $exeInst -Argumentos @('install-service', '--respuestas', $Ini, '--json') -AlEvento $Pinta
        if ($res.Codigo -ne 0 -and $res.Codigo -ne 3) { throw 'Service install failed.' }
        $res = Invoke-ExeMonitor -Exe $exeInst -Argumentos @('cadena', '--respuestas', $Ini, '--clave-stdin', '--json') -Entrada $Clave -AlEvento { param($e) if (-not ($e.PSObject.Properties.Name -contains 'cadena')) { & $Pinta $e } }
        $ev = @($res.Eventos | Where-Object { $_.PSObject.Properties.Name -contains 'cadena' }) | Select-Object -First 1
        if ($res.Codigo -ne 0 -or -not $ev) { throw 'Could not register the shared key.' }
        return [pscustomobject]@{ Codigo = 0; Cadena = [string]$ev.cadena }
    }
    catch {
        & $Pinta ([pscustomobject]@{ paso = 'instalacion'; estado = 'error'; mensaje = "$($_.Exception.Message) Undoing the install." })
        $exeLimpieza = if (Test-Path -LiteralPath (Join-Path $rutaInst $script:ExeNombre)) { Join-Path $rutaInst $script:ExeNombre } else { $exe }
        $datosPrevios = Test-Path -LiteralPath (Join-Path $rutaDatos 'monitor.sqlite')
        $arg = @('uninstall', '--respuestas', $Ini, '--json') + $(if ($datosPrevios) { @() } else { @('--purge') })
        [void](Invoke-ExeMonitor -Exe $exeLimpieza -Argumentos $arg -AlEvento $Pinta)
        foreach ($e in ($script:ElementosPaquete + @($script:ScriptDesinstalar, $script:IniInstalado))) {
            Remove-Item -LiteralPath (Join-Path $rutaInst $e) -Recurse -Force -ErrorAction SilentlyContinue
        }
        Remove-CarpetaVacia $rutaInst
        return [pscustomobject]@{ Codigo = 2; Cadena = $null }
    }
}

# ---------------------------------------------------------------- modo sin ventana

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
            $previa = Get-CarpetaInstalada (Get-RespuestaInicial -Ruta $Respuestas).general.nombre_servicio
            if (-not $origen -and $previa -and (Test-Path -LiteralPath (Join-Path $previa $script:IniInstalado))) { $origen = Join-Path $previa $script:IniInstalado }
        }
        $valores = Get-RespuestaInicial -Ruta $origen
        Write-IniMonitor -Ruta $ini -Secciones $valores
        if ($Reinstalar) {
            if (-not (Test-AntesDeReinstalar -Exe $script:Exe -Ini $ini)) { return 1 }
            # la desinstalacion usa la carpeta donde esta instalado, aunque las respuestas nuevas digan otra
            $antes = Get-RespuestaInicial -Ruta $origen
            if ($previa) { $antes.general.ruta_instalacion = $previa }
            $rc = Invoke-ReinstalarPrevio -Valores $antes
            if ($rc -ne 0) { return $rc }
        }
        $clave = $(if ($ClaveAlta) { $ClaveAlta } else { $script:ClaveAltaPorDefecto })
        $r = Invoke-InstalacionBackend -Ini $ini -Clave $clave -Pinta { param($e) Write-EventoPaso $e }
        if ($r.Cadena) {
            if ($ArchivoCadena) { [System.IO.File]::WriteAllText($ArchivoCadena, $r.Cadena, (New-Object System.Text.UTF8Encoding $false)) }
            $puerto = Get-IniValor (Read-IniMonitor -Ruta $ini) 'servidor' 'puerto'
            $hostPublico = Get-IniValor (Read-IniMonitor -Ruta $ini) 'servidor' 'host_publico'
            Write-Host "Central server installed. Install a detector with:" -ForegroundColor Cyan
            Write-Host "  .\seidor-sbo-webclient-monitor-services.ps1 -Backend https://${hostPublico}:${puerto}" -ForegroundColor Cyan
        }
        return $r.Codigo
    }
    finally { Remove-DirectorioTemporalMonitor $temp }
}

# ---------------------------------------------------------------- ventana (asistente: Settings -> Installing -> Result)

function Write-RespuestasVentana {
    $c = $script:c
    $s = Get-RespuestaInicial -Ruta $Respuestas
    $s.general.ruta_datos = $c.datos.Text.Trim(); $s.general.ruta_instalacion = $c.inst.Text.Trim()
    $s.servidor.puerto = $c.puerto.Text.Trim(); $s.servidor.host_publico = $c.host.Text.Trim()
    # un fichero por llamada: la ventana sigue viva mientras el exe lee el anterior
    $ruta = Join-Path $script:temp "respuestas-$([guid]::NewGuid().ToString('N')).ini"
    Write-IniMonitor -Ruta $ruta -Secciones $s
    return $ruta
}

# Una llamada a "validar" del exe y pintado de sus hallazgos bajo cada campo. Devuelve $true si no hay errores.
function Invoke-ValidacionVentana {
    if ($script:Instalando -or $script:Asistente.Indice -ne 0) { return $false }
    $c = $script:c
    $ruta = Write-RespuestasVentana
    $res = Invoke-ExeMonitor -Exe $script:ExeValidacion -Argumentos @('validar', '--respuestas', $ruta, '--json')
    if ($script:Instalando -or $script:Asistente.Indice -ne 0) { return $false }
    $r = Update-EstadosValidacion -Eventos $res.Eventos -Etiquetas $script:est -Tema $script:tema
    $otros = @($r.Sueltos | Where-Object { $_.estado -ne 'ok' })
    $script:v.Aviso.Text = if ($otros.Count -gt 0) { ($otros | ForEach-Object { $_.mensaje }) -join ' ' } else { '' }
    $correcto = ($res.Codigo -ne 1 -and $r.Errores -eq 0)
    if (-not $c.host.Text.Trim()) {
        $script:est['servidor.host_publico'].Text = 'Required.'
        $script:est['servidor.host_publico'].ForeColor = Get-ColorNivel $script:tema 'error'
        $correcto = $false
    }
    $script:v.BotonPrincipal.Enabled = $correcto
    return $correcto
}

function Invoke-InstalarDesdeVentana {
    # se vuelve a validar con lo que hay ahora: pudo cambiar un campo despues de la ultima validacion
    $script:v.BotonPrincipal.Enabled = $false
    if (-not (Invoke-ValidacionVentana)) { return }
    if ($script:v.Form.DialogResult -eq 'Cancel') { return }   # cerro la ventana mientras se comprobaba
    $ruta = Write-RespuestasVentana
    $direccion = "$($script:c.host.Text.Trim()):$($script:c.puerto.Text.Trim())"
    # sin GetNewClosure: un cierre no veria $ClaveAlta ni $script:ClaveAltaPorDefecto (la clave llegaba vacia)
    Invoke-InstalacionAsistente -Accion {
        param($pinta)
        $r = Invoke-InstalacionBackend -Ini $ruta -Clave $(if ($ClaveAlta) { $ClaveAlta } else { $script:ClaveAltaPorDefecto }) -Pinta $pinta
        if ($r.Codigo -eq 0) {
            return @{ Correcto = $true; Titulo = 'Central server installed'; Copiar = $direccion
                Detalle = "Web UI: https://$direccion/`r`n`r`nNow install the detector on each SAP server. Copy this address and paste it into ""Central server address"":" }
        }
        return @{ Correcto = $false; Titulo = 'Installation failed'
            Detalle = $(if ($r.Codigo -eq 1) { 'Nothing was installed.' } else { 'The install was undone.' }) + ' Press Back to fix the settings and try again.' }
    }
}

function Show-VentanaInstalador {
    $v = New-VentanaMonitor -Titulo "Install - $script:Producto" -Producto $script:Producto -CarpetaMarca (Join-Path $PSScriptRoot 'branding') -TextoBoton 'Install'
    $tema = $v.Tema
    $ini0 = Get-RespuestaInicial -Ruta $Respuestas
    $temp = New-DirectorioTemporalMonitor
    $script:ExeValidacion = Copy-ExeATemporal -Exe $script:Exe -Temporal $temp
    $c = @{}
    $est = @{}
    $tabla = New-TablaFormulario

    $c.host = New-Object System.Windows.Forms.TextBox; $c.host.Text = $ini0.servidor.host_publico
    $est['servidor.host_publico'] = Add-FilaFormulario $tabla 'Name of this machine' $c.host $tema 'The SAP servers connect to this name. It is also stored in the HTTPS certificate.'
    $c.puerto = New-Object System.Windows.Forms.TextBox; $c.puerto.Text = $ini0.servidor.puerto
    $est['servidor.puerto'] = Add-FilaFormulario $tabla 'HTTPS port' $c.puerto $tema 'Port for the web UI and for detector connections.'
    $c.inst = New-CampoRuta $ini0.general.ruta_instalacion
    $est['general.ruta_instalacion'] = Add-FilaFormulario $tabla 'Install folder' $c.inst.Tag $tema 'Application files only.'
    $c.datos = New-CampoRuta $ini0.general.ruta_datos
    $est['general.ruta_datos'] = Add-FilaFormulario $tabla 'Data folder (can grow large)' $c.datos.Tag $tema 'Database, settings, certificate and logs.'
    $est['general.ruta_logs'] = New-Object System.Windows.Forms.Label
    foreach ($k in 'servidor.certificado', 'servidor.ruta_pfx') { $est[$k] = New-Object System.Windows.Forms.Label }

    $pagina = New-PaginaAsistente $v
    $pagina.Controls.Add($tabla)
    Initialize-Asistente $v @(@{ Nombre = 'Settings'; Panel = $pagina; Boton = 'Install' })

    # Los manejadores son bloques normales (no cierres): leen el estado de la ventana de variables del script.
    $script:c = $c; $script:est = $est; $script:v = $v; $script:temp = $temp; $script:tema = $tema

    $script:Temporizador = New-TemporizadorValidacion -Accion { [void](Invoke-ValidacionVentana) }
    foreach ($k in 'puerto', 'host', 'datos', 'inst') { Register-ValidacionCampo $c[$k] $script:Temporizador }
    $v.BotonPrincipal.Add_Click({
        if ($script:Asistente.Indice -eq 0) { Invoke-InstalarDesdeVentana }
        else { Show-PasoAsistente ($script:Asistente.Indice + 1) }
    })
    $v.BotonAtras.Add_Click({ Show-PasoAsistente 0; [void](Invoke-ValidacionVentana) })

    $script:VentanaActiva = $true
    $script:Instalando = $false
    Show-PasoAsistente 0
    try {
        if ($Captura) {
            [void](Invoke-ValidacionVentana)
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
    $rc = Invoke-DesdeClon -Rol 'backend' -Script $script:ScriptPropio -Scripts @($script:ScriptPropio, $script:ScriptDesinstalar) -Parametros $PSBoundParameters
    if ($null -ne $rc) { exit $rc }
    Write-Error "$script:Exe not found. Run this script from the unzipped package or from a clone of the repository."
    exit 2
}
if ($Silencioso -or $Reinstalar) { exit (Invoke-ModoSilencioso) }
exit (Show-VentanaInstalador)
