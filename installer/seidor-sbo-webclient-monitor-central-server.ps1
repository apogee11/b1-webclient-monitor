#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Installs the central server (Backend) of Seidor B1 Web Client Monitor.
.DESCRIPTION
    Unattended install in ONE command:  .\seidor-sbo-webclient-monitor-central-server.ps1 -Silencioso   (defaults: port 8899,
    self-signed certificate, 30-day retention, shared UAT enrollment key). With no parameters it opens a
    step-by-step wizard (settings, install progress, result, certificate). It only collects values, writes respuestas.ini and runs B1Monitor.Backend.dll with the
    Microsoft-signed dotnet.exe from the package's private runtime (validar, init, install-service, cadena): all
    logic and validation live in the assembly. There is NO .exe of our own: the central server runs as a SCHEDULED TASK at
    machine startup (account NT AUTHORITY\LOCAL SERVICE, no administrator rights).
    The central server always creates its own self-signed HTTPS certificate. Its public part is left in
    %ProgramFiles%\Seidor\B1WebClientMonitor\Certificate\central-server.cer: import it in Trusted Root Certification
    Authorities (Local Computer) on each computer that opens the web UI. Uninstalling removes that copy.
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
.PARAMETER ArchivoCertificado
    Also saves the server certificate (public part only, .cer) to this file. With the window, it is the proposed file name
    in the last step. A failed save is reported and does not undo the install.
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
    [string]$ArchivoCertificado,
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
            puerto = '8899'; retencion_dias = '30'; host_publico = $env:COMPUTERNAME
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

# Guarda el certificado PUBLICO (.cer, nunca la clave privada) con el exe instalado. Devuelve @{ Correcto; Ruta; Mensaje }; no lanza.
function Save-CertificadoMonitor {
    param([string]$Exe, [string]$Ini, [string]$Destino)
    try {
        if (-not $Destino.Trim()) { throw 'Enter the file to save to.' }
        $ruta = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Destino.Trim())
        if (Test-Path -LiteralPath $ruta -PathType Container) { $ruta = Join-Path $ruta 'central-server.cer' }
        # con otra extension Windows no lo abre como certificado, y asi no se pisa por error otro fichero
        if ([System.IO.Path]::GetExtension($ruta) -notin '.cer', '.crt') { $ruta += '.cer' }
        $res = Invoke-ExeMonitor -Exe $Exe -Argumentos @('cert', '--respuestas', $Ini, '--exportar', $ruta, '--json')
        if ($res.Codigo -ne 0 -and $res.Codigo -ne 3) { throw (@($res.Eventos | Where-Object { $_.estado -eq 'error' } | ForEach-Object { $_.mensaje }) -join ' ') }
        return @{ Correcto = $true; Ruta = $ruta; Mensaje = "Certificate saved to $ruta" }
    }
    catch { return @{ Correcto = $false; Ruta = $null; Mensaje = "Could not save the certificate. $($_.Exception.GetBaseException().Message)" } }
}

# Deja la copia publica en su sitio conocido. Un fallo es un aviso: la instalacion ya esta hecha.
function Publish-CertificadoConocido {
    param([string]$Exe, [string]$Ini, [scriptblock]$Pinta)
    try {
        [void](New-Item -ItemType Directory -Force -Path (Split-Path -Parent $script:CertificadoPublico))
        if (Test-Path -LiteralPath $script:CertificadoPublico) { Remove-Item -LiteralPath $script:CertificadoPublico -Force }
        $s = Save-CertificadoMonitor -Exe $Exe -Ini $Ini -Destino $script:CertificadoPublico
        if (-not $s.Correcto) { throw $s.Mensaje }
        & $Pinta ([pscustomobject]@{ paso = 'certificado'; estado = 'ok'; mensaje = $s.Mensaje })
    }
    catch { & $Pinta ([pscustomobject]@{ paso = 'certificado'; estado = 'aviso'; mensaje = $_.Exception.Message }) }
}

# Ejecuta la instalacion completa con las respuestas ya escritas en $Ini. Devuelve @{ Codigo; Cadena; Exe; Ini } (los dos
# ultimos, los instalados, solo si fue bien).
function Invoke-InstalacionBackend {
    param([string]$Ini, [scriptblock]$Pinta, [string]$Clave = $script:ClaveAltaPorDefecto)
    $r = Read-IniMonitor -Ruta $Ini
    $rutaInst = Get-IniValor $r 'general' 'ruta_instalacion'
    $rutaDatos = Get-IniValor $r 'general' 'ruta_datos'
    $exe = $script:Exe

    $res = Invoke-ExeMonitor -Exe $exe -Argumentos @('init', '--respuestas', $Ini, '--json') -AlEvento $Pinta
    if ($res.Codigo -eq 1) { return [pscustomobject]@{ Codigo = 1; Cadena = $null } }
    # el aviso de "el certificado ha cambiado" se repite en la pagina de resultado de la ventana
    $aviso = @($res.Eventos | Where-Object { $_.paso -eq 'certificado' -and $_.estado -eq 'aviso' } | ForEach-Object { $_.mensaje }) -join ' '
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
        $iniInst = Join-Path $rutaInst $script:IniInstalado
        Publish-CertificadoConocido -Exe $exeInst -Ini $iniInst -Pinta $Pinta
        return [pscustomobject]@{ Codigo = 0; Cadena = [string]$ev.cadena; Exe = $exeInst; Ini = $iniInst; Aviso = $aviso }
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
            if ($ArchivoCertificado) {
                $s = Save-CertificadoMonitor -Exe $r.Exe -Ini $r.Ini -Destino $ArchivoCertificado
                Write-EventoPaso ([pscustomobject]@{ paso = 'certificado'; estado = $(if ($s.Correcto) { 'ok' } else { 'aviso' }); mensaje = $s.Mensaje })
            }
            Write-Host "Server certificate for browsers (import in Trusted Root Certification Authorities, Local Computer): $script:CertificadoPublico" -ForegroundColor Cyan
        }
        return $r.Codigo
    }
    finally { Remove-DirectorioTemporalMonitor $temp }
}

# ---------------------------------------------------------------- ventana (asistente: Settings -> Installing -> Result -> Certificate)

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
            $script:Instalado = $r
            return @{ Correcto = $true; Titulo = 'Central server installed'; Copiar = $direccion
                Detalle = $(if ($r.Aviso) { "WARNING: $($r.Aviso)`r`n`r`n" }) + "Web UI: https://$direccion/`r`n`r`nNow install the detector on each SAP server. Press Next to save the server certificate for your browsers.`r`n`r`nCopy this address and paste it into ""Central server address"":" }
        }
        return @{ Correcto = $false; Titulo = 'Installation failed'
            Detalle = $(if ($r.Codigo -eq 1) { 'Nothing was installed.' } else { 'The install was undone.' }) + ' Press Back to fix the settings and try again.' }
    }
}

function Invoke-GuardarCertificadoVentana {
    $script:v.BotonPrincipal.Enabled = $false
    $s = Save-CertificadoMonitor -Exe $script:Instalado.Exe -Ini $script:Instalado.Ini -Destino $script:cajaCertificado.Text
    if ($s.Correcto) { $script:cajaCertificado.Text = $s.Ruta }
    $script:estadoCertificado.Text = $s.Mensaje
    $script:estadoCertificado.ForeColor = Get-ColorNivel $script:tema $(if ($s.Correcto) { 'ok' } else { 'error' })
    $script:v.BotonPrincipal.Enabled = $true
}

# Ultimo paso: guardar el .cer. No usa el dialogo si no se pulsa "Browse...": la caja ya trae un destino valido.
function New-PaginaCertificado {
    param($Ventana)
    $pagina = New-PaginaAsistente $Ventana -AltoMinimo 330
    $explica = New-Object System.Windows.Forms.Label
    $explica.Name = 'explicaCertificado'
    $explica.Text = 'Save the server certificate (public part only), then import it on each computer that opens the web UI so the browser trusts it.'
    $fila = New-Object System.Windows.Forms.TableLayoutPanel
    $fila.Dock = 'Top'; $fila.AutoSize = $true; $fila.ColumnCount = 2
    [void]$fila.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle ([System.Windows.Forms.SizeType]::Percent), 100))
    [void]$fila.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle ([System.Windows.Forms.SizeType]::AutoSize)))
    $caja = New-Object System.Windows.Forms.TextBox
    $caja.Name = 'rutaCertificado'; $caja.Anchor = 'Left,Right'
    $caja.Text = $(if ($ArchivoCertificado) { $ArchivoCertificado } else { Join-Path ([Environment]::GetFolderPath('Desktop')) "B1Monitor-$env:COMPUTERNAME.cer" })
    $examinar = New-Boton 'Browse...' 'botonExaminar' $Ventana.Tema
    $examinar.Add_Click({
        $d = New-Object System.Windows.Forms.SaveFileDialog
        $d.Filter = 'Certificate (*.cer)|*.cer'
        # abre donde apunta la caja; con una ruta mal escrita se queda el dialogo por defecto
        try {
            $texto = $script:cajaCertificado.Text.Trim()
            $d.FileName = [System.IO.Path]::GetFileName($texto)
            $carpeta = [System.IO.Path]::GetDirectoryName($texto)
            if ($carpeta -and [System.IO.Path]::IsPathRooted($carpeta) -and (Test-Path -LiteralPath $carpeta -PathType Container)) { $d.InitialDirectory = $carpeta }
        }
        catch { Write-Verbose $_.Exception.Message }
        if ($d.ShowDialog() -eq 'OK') { $script:cajaCertificado.Text = $d.FileName }
    })
    $fila.Controls.Add($caja, 0, 0)
    $fila.Controls.Add($examinar, 1, 0)
    $estado = New-Object System.Windows.Forms.Label
    $estado.Name = 'estadoCertificado'
    $ayuda = New-Object System.Windows.Forms.Label
    $ayuda.Name = 'ayudaCertificado'
    $ayuda.Text = "To import it (as administrator):`r`n" +
        "1. Copy the file to the computer and double-click it.`r`n" +
        "2. Install Certificate > Local Machine.`r`n" +
        "3. Place all certificates in the following store > Browse > Trusted Root Certification Authorities.`r`n" +
        "4. Finish, then restart the browser.`r`n`r`n" +
        "You can get it later: a copy stays on this machine in`r`n$script:CertificadoPublico"
    foreach ($l in $explica, $estado, $ayuda) {
        $l.Dock = 'Top'; $l.AutoSize = $true; $l.MaximumSize = New-Object System.Drawing.Size 760, 0
        $l.Padding = New-Object System.Windows.Forms.Padding 0, 4, 0, 10
    }
    # en un panel con Dock, el ultimo anadido queda arriba
    $pagina.Controls.AddRange(@($ayuda, $estado, $fila, $explica))
    $pagina.Add_SizeChanged({
        foreach ($l in @($this.Controls | Where-Object { $_ -is [System.Windows.Forms.Label] })) {
            $l.MaximumSize = New-Object System.Drawing.Size ([Math]::Max(200, $this.ClientSize.Width - 8)), 0
        }
    })
    $script:cajaCertificado = $caja; $script:estadoCertificado = $estado
    return $pagina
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

    $pagina = New-PaginaAsistente $v
    $pagina.Controls.Add($tabla)
    Initialize-Asistente $v @(@{ Nombre = 'Settings'; Panel = $pagina; Boton = 'Install' }) `
        -PasosFinales @(@{ Nombre = 'Certificate'; Panel = (New-PaginaCertificado $v); Boton = 'Save certificate' })

    # Los manejadores son bloques normales (no cierres): leen el estado de la ventana de variables del script.
    $script:c = $c; $script:est = $est; $script:v = $v; $script:temp = $temp; $script:tema = $tema

    $script:Temporizador = New-TemporizadorValidacion -Accion { [void](Invoke-ValidacionVentana) }
    foreach ($k in 'puerto', 'host', 'datos', 'inst') { Register-ValidacionCampo $c[$k] $script:Temporizador }
    $v.BotonPrincipal.Add_Click({
        if ($script:Asistente.Indice -eq 0) { Invoke-InstalarDesdeVentana }
        elseif ($script:Asistente.Indice -eq $script:Asistente.Datos + 2) { Invoke-GuardarCertificadoVentana }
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
