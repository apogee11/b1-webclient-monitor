#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Installs the central server (Backend) of Seidor B1 Web Client Monitor.
.DESCRIPTION
    Unattended install in ONE command:  .\seidor-sbo-webclient-monitor-backend.ps1 -Silencioso   (defaults: port 8899,
    self-signed certificate, 30-day retention, shared UAT enrollment key). With no parameters it opens a
    window showing every field. It only collects values, writes respuestas.ini and runs B1Monitor.Backend.dll with the
    Microsoft-signed dotnet.exe from the package's private runtime (validar, init, install-service, cadena): all
    logic and validation live in the assembly. There is NO .exe of our own: the central server runs as a SCHEDULED TASK at
    machine startup (account NT AUTHORITY\LOCAL SERVICE, no administrator rights).
    If an install already exists it refuses (exit code 1) and points to the uninstall script (or use -Reinstalar).
.PARAMETER Respuestas
    .ini file with initial values (with -Silencioso, the values to use). Missing keys take the default value.
.PARAMETER Silencioso
    No window: installs from the answers and exits. Exit codes: 0 success, 1 nothing done (validation or already installed), 2 failure (rolled back).
.PARAMETER ContrasenaPfx
    Password of the .pfx (SecureString). Only with -Silencioso and a pfx certificate; passed to the assembly on standard input.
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
    [System.Security.SecureString]$ContrasenaPfx,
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
$script:ScriptPropio = 'seidor-sbo-webclient-monitor-backend.ps1'
$script:ScriptDesinstalar = 'seidor-sbo-webclient-monitor-backend-uninstall.ps1'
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
    return $v
}

# Ejecuta la instalacion completa con las respuestas ya escritas en $Ini. Devuelve @{ Codigo; Cadena }.
function Invoke-InstalacionBackend {
    param([string]$Ini, [string]$ContrasenaPlano, [scriptblock]$Pinta, [string]$Clave = $script:ClaveAltaPorDefecto)
    $r = Read-IniMonitor -Ruta $Ini
    $rutaInst = Get-IniValor $r 'general' 'ruta_instalacion'
    $rutaDatos = Get-IniValor $r 'general' 'ruta_datos'
    $usaPfx = (Get-IniValor $r 'servidor' 'certificado') -eq 'pfx'
    $stdin = @{}
    if ($usaPfx) { $stdin.Entrada = $ContrasenaPlano }
    $pfxArg = if ($usaPfx) { @('--pfx-stdin') } else { @() }
    $exe = $script:Exe

    $res = Invoke-ExeMonitor -Exe $exe -Argumentos (@('init', '--respuestas', $Ini, '--json') + $pfxArg) @stdin -AlEvento $Pinta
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
        Remove-Item -LiteralPath $rutaInst -Force -ErrorAction SilentlyContinue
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
        $valores = Get-RespuestaInicial -Ruta $Respuestas
        if ($Reinstalar) {
            $rc = Invoke-ReinstalarPrevio -Valores $valores
            if ($rc -ne 0) { return $rc }
        }
        Write-IniMonitor -Ruta $ini -Secciones $valores
        $plano = ConvertTo-TextoPlano $ContrasenaPfx
        $clave = $(if ($ClaveAlta) { $ClaveAlta } else { $script:ClaveAltaPorDefecto })
        $r = Invoke-InstalacionBackend -Ini $ini -ContrasenaPlano $plano -Clave $clave -Pinta { param($e) Write-EventoPaso $e }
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

# ---------------------------------------------------------------- ventana unica

function Update-VisibilidadPfx {
    $esPfx = ($script:c.cert.SelectedItem -eq 'my own (.pfx)')
    $script:c.pfx.Tag.Enabled = $esPfx
    $script:c.clave.Enabled = $esPfx
}

function Write-RespuestasVentana {
    $c = $script:c
    $s = Get-ValoresPorDefecto
    $s.general.ruta_datos = $c.datos.Text.Trim(); $s.general.ruta_instalacion = $c.inst.Text.Trim()
    $s.servidor.puerto = $c.puerto.Text.Trim(); $s.servidor.host_publico = $c.host.Text.Trim()
    $s.servidor.certificado = $(if ($c.cert.SelectedItem -eq 'my own (.pfx)') { 'pfx' } else { 'autofirmado' })
    $s.servidor.ruta_pfx = $(if ($c.cert.SelectedItem -eq 'my own (.pfx)') { $c.pfx.Text.Trim() } else { '' })
    $ruta = Join-Path $script:temp 'respuestas.ini'
    Write-IniMonitor -Ruta $ruta -Secciones $s
    return $ruta
}

# Validacion en vivo: una llamada a "validar" del exe y pintado de sus hallazgos junto a cada campo.
function Invoke-ValidacionVentana {
    if ($script:Instalando) { return }
    $c = $script:c
    $ruta = Write-RespuestasVentana
    $argumentos = @('validar', '--respuestas', $ruta, '--json')
    $extra = @{}
    if ($c.cert.SelectedItem -eq 'my own (.pfx)') { $argumentos += '--pfx-stdin'; $extra.Entrada = $c.clave.Text }
    $res = Invoke-ExeMonitor -Exe $script:ExeValidacion -Argumentos $argumentos @extra
    Register-CosteValidacion $res.Milisegundos
    $r = Update-EstadosValidacion -Eventos $res.Eventos -Etiquetas $script:est -Tema $script:tema
    $otros = @($r.Sueltos | Where-Object { $_.estado -ne 'ok' })
    $script:v.Aviso.Text = if ($otros.Count -gt 0) { ($otros | ForEach-Object { $_.mensaje }) -join ' ' } else { '' }
    $script:v.BotonPrincipal.Enabled = ($res.Codigo -ne 1 -and $r.Errores -eq 0)
}

function Invoke-InstalarDesdeVentana {
    $v = $script:v
    $script:Instalando = $true
    $v.BotonPrincipal.Enabled = $false
    $script:tabla.Enabled = $false
    try {
        $ruta = Write-RespuestasVentana
        $r = Invoke-InstalacionBackend -Ini $ruta -ContrasenaPlano $script:c.clave.Text -Clave $(if ($ClaveAlta) { $ClaveAlta } else { $script:ClaveAltaPorDefecto }) -Pinta { param($e) Add-EventoRegistro $script:v $e }
        if ($r.Codigo -eq 0) {
            $script:txtCadena.Text = "$($script:c.host.Text.Trim()):$($script:c.puerto.Text.Trim())"
            $script:panelCadena.Visible = $true
            $v.Aviso.Text = 'Installed. Now install the detector on each SAP server.'
            $v.BotonPrincipal.Text = 'Installed'
        }
        else {
            $v.Aviso.Text = if ($r.Codigo -eq 1) { 'Nothing was installed. See the log.' } else { 'Install failed and was undone. See the log.' }
            $script:Instalando = $false
            $script:tabla.Enabled = $true
            Invoke-ValidacionVentana
        }
    }
    finally { $script:c.clave.Text = '' }
}

function Show-VentanaInstalador {
    $v = New-VentanaMonitor -Titulo "Install - $script:Producto" -Producto $script:Producto -CarpetaMarca (Join-Path $PSScriptRoot 'branding') -TextoBoton 'Install' -Alto 700
    $tema = $v.Tema
    $ini0 = Get-RespuestaInicial -Ruta $Respuestas
    $temp = New-DirectorioTemporalMonitor
    $script:ExeValidacion = Copy-ExeATemporal -Exe $script:Exe -Temporal $temp
    $c = @{}
    $est = @{}
    $tabla = New-TablaFormulario

    $c.puerto = New-Object System.Windows.Forms.TextBox; $c.puerto.Text = $ini0.servidor.puerto
    $est['servidor.puerto'] = Add-FilaFormulario $tabla 'HTTPS port' $c.puerto $tema 'Port for the web UI and for detector connections.'
    $c.host = New-Object System.Windows.Forms.TextBox; $c.host.Text = $ini0.servidor.host_publico
    $est['servidor.host_publico'] = Add-FilaFormulario $tabla 'Hostname of this machine (reachable from the SAP servers)' $c.host $tema 'The SAP servers connect to this name. It is also stored in the HTTPS certificate.'
    $c.inst = New-CampoRuta $ini0.general.ruta_instalacion
    $est['general.ruta_instalacion'] = Add-FilaFormulario $tabla 'Install folder' $c.inst.Tag $tema 'Application files only.'
    $c.datos = New-CampoRuta $ini0.general.ruta_datos
    $est['general.ruta_datos'] = Add-FilaFormulario $tabla 'Data folder' $c.datos.Tag $tema 'Database, settings, certificate and logs.'
    $pista = New-Object System.Windows.Forms.Label
    $pista.Text = 'Can grow large (history and logs).'; $pista.AutoSize = $true; $pista.ForeColor = [System.Drawing.SystemColors]::GrayText
    [void](Add-FilaFormulario $tabla '' $pista $tema)
    $est['general.ruta_logs'] = New-Object System.Windows.Forms.Label
    $c.cert = New-Object System.Windows.Forms.ComboBox; $c.cert.DropDownStyle = 'DropDownList'
    [void]$c.cert.Items.AddRange(@('self-signed', 'my own (.pfx)'))
    $c.cert.SelectedItem = $(if ($ini0.servidor.certificado -eq 'pfx') { 'my own (.pfx)' } else { 'self-signed' })
    $est['servidor.certificado'] = Add-FilaFormulario $tabla 'Certificate' $c.cert $tema 'Self-signed: the installer creates it. My own: use a .pfx file.'
    $c.pfx = New-CampoRuta $ini0.servidor.ruta_pfx -Filtro 'Certificate (*.pfx)|*.pfx'
    $est['servidor.ruta_pfx'] = Add-FilaFormulario $tabla '.pfx file' $c.pfx.Tag $tema
    $c.clave = New-Object System.Windows.Forms.TextBox; $c.clave.UseSystemPasswordChar = $true
    $est['servidor.pfx_contrasena'] = Add-FilaFormulario $tabla '.pfx password' $c.clave $tema

    $panelCadena = New-Object System.Windows.Forms.Panel
    $panelCadena.Dock = 'Top'; $panelCadena.Height = 118; $panelCadena.Visible = $false
    $lblCadena = New-Object System.Windows.Forms.Label
    $lblCadena.Text = 'Enter this address in the detector installer on each SAP server.'
    $lblCadena.Dock = 'Top'; $lblCadena.Height = 22
    $txtCadena = New-Object System.Windows.Forms.TextBox
    $txtCadena.Multiline = $true; $txtCadena.ReadOnly = $true; $txtCadena.Font = $tema.FuenteMono; $txtCadena.Dock = 'Top'; $txtCadena.Height = 56
    $btnCopiar = New-Object System.Windows.Forms.Button
    $btnCopiar.Text = 'Copy'; $btnCopiar.Dock = 'Top'; $btnCopiar.Height = 30
    $btnCopiar.Add_Click({ [System.Windows.Forms.Clipboard]::SetText($txtCadena.Text) }.GetNewClosure())
    $panelCadena.Controls.AddRange(@($btnCopiar, $txtCadena, $lblCadena))

    $v.Contenido.Controls.Add($panelCadena)
    $v.Contenido.Controls.Add($tabla)

    # Los manejadores son bloques normales (no cierres): leen el estado de la ventana de variables del script.
    $script:c = $c; $script:est = $est; $script:v = $v; $script:temp = $temp; $script:tema = $tema
    $script:tabla = $tabla; $script:txtCadena = $txtCadena; $script:panelCadena = $panelCadena

    $script:Temporizador = New-TemporizadorValidacion -Accion { Invoke-ValidacionVentana }
    foreach ($k in 'puerto', 'host', 'clave') { Register-ValidacionCampo $c[$k] $script:Temporizador }
    foreach ($k in 'datos', 'inst', 'pfx') { Register-ValidacionCampo $c[$k] $script:Temporizador }
    $c.cert.Add_SelectedIndexChanged({ Update-VisibilidadPfx; $script:Temporizador.Stop(); $script:Temporizador.Start() })
    $v.BotonPrincipal.Add_Click({ Invoke-InstalarDesdeVentana })

    $script:VentanaActiva = $true
    $script:Instalando = $false
    Update-VisibilidadPfx
    try {
        if ($Captura) {
            Invoke-ValidacionVentana
            Save-CapturaVentana $v $Captura
            return 0
        }
        $v.Form.Add_Shown({ Invoke-ValidacionVentana })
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
if ($Silencioso) { exit (Invoke-ModoSilencioso) }
exit (Show-VentanaInstalador)
