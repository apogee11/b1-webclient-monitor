#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Uninstalls the central server (Backend) of Seidor B1 Web Client Monitor.
.DESCRIPTION
    Removes the scheduled task and asks whether to delete the data as well (database, settings and certificate). If the data is kept, a later
    install reuses it (that is how you update). It never touches anything in SAP.
    Uses respuestas-instalacion.ini from its own folder (left by the installer) or the file given in -Respuestas.
.PARAMETER Respuestas
    .ini file of the install. Defaults to respuestas-instalacion.ini next to this script.
.PARAMETER Silencioso
    No window. Exit codes: 0 success, 1 nothing done (invalid answers), 2 failure.
.PARAMETER BorrarDatos
    With -Silencioso, also deletes data and logs (--purge). Without it they are kept.
.PARAMETER Captura
    Builds the window, saves a PNG screenshot at that path and exits (window tests; uninstalls nothing).
#>
[CmdletBinding()]
param(
    [string]$Respuestas,
    [switch]$Silencioso,
    [switch]$BorrarDatos,
    [string]$Captura
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'comun.ps1')

$script:Producto = 'Seidor B1 Web Client Monitor: Central server'
$script:ExeNombre = 'app\B1Monitor.Backend.dll'      # ensamblado gestionado; se ejecuta con runtime\dotnet.exe
$script:ScriptsPropios = @('seidor-sbo-webclient-monitor-central-server.ps1', 'seidor-sbo-webclient-monitor-central-server-uninstall.ps1',
    'seidor-sbo-webclient-monitor-backend.ps1', 'seidor-sbo-webclient-monitor-backend-uninstall.ps1')   # nombres anteriores
$script:IniInstalado = 'respuestas-instalacion.ini'

# Desinstala con el exe y limpia la carpeta de instalacion (solo lo que puso el instalador). Devuelve el codigo de salida.
function Invoke-DesinstalacionBackend {
    param([string]$Ini, [bool]$Purgar, [scriptblock]$Pinta)
    $r = Read-IniMonitor -Ruta $Ini
    $rutaInst = Get-IniValor $r 'general' 'ruta_instalacion'
    $exe = Join-Path $rutaInst $script:ExeNombre
    if (-not (Test-Path -LiteralPath $exe)) { $exe = Join-Path $PSScriptRoot $script:ExeNombre }
    if (-not (Test-Path -LiteralPath $exe)) {
        & $Pinta ([pscustomobject]@{ paso = 'uninstall'; estado = 'error'; mensaje = "$script:ExeNombre not found in $rutaInst or next to the script." })
        return 1
    }
    # Con un .dll no hay copia temporal (solo se lee); el runtime privado se borra con el resto despues, cuando el proceso ya ha terminado.
    $temp = New-DirectorioTemporalMonitor
    try {
        $exeTemp = Copy-ExeATemporal -Exe $exe -Temporal $temp
        $argumentos = @('uninstall', '--respuestas', $Ini, '--json')
        if ($Purgar) { $argumentos += '--purge' }
        $res = Invoke-ExeMonitor -Exe $exeTemp -Argumentos $argumentos -AlEvento $Pinta
        if ($res.Codigo -ne 0 -and $res.Codigo -ne 3) { return $res.Codigo }
        if ($rutaInst -and (Test-Path -LiteralPath (Join-Path $rutaInst $script:ExeNombre))) {
            Set-Location -Path ([System.IO.Path]::GetTempPath())
            & $Pinta ([pscustomobject]@{ paso = 'archivos'; estado = 'inicio'; mensaje = "Removing files from $rutaInst." })
            foreach ($e in @('app', 'runtime', 'branding', 'comun.ps1', $script:IniInstalado) + $script:ScriptsPropios) {
                Remove-Item -LiteralPath (Join-Path $rutaInst $e) -Recurse -Force -ErrorAction SilentlyContinue
            }
            Remove-CarpetaVacia $rutaInst
            Remove-PadresVaciosSeidor $rutaInst
            & $Pinta ([pscustomobject]@{ paso = 'archivos'; estado = 'ok'; mensaje = 'Files removed. Other files in the folder were left alone.' })
        }
        # La copia publica del certificado la puso el instalador (una reinstalacion la repone, aun conservando los datos); las que
        # haya guardado la persona no se tocan.
        if (Test-Path -LiteralPath $script:CertificadoPublico) { Remove-Item -LiteralPath $script:CertificadoPublico -Force -ErrorAction SilentlyContinue }
        $carpetaCert = Split-Path -Parent $script:CertificadoPublico
        Remove-CarpetaVacia $carpetaCert
        Remove-PadresVaciosSeidor $carpetaCert
        if ($Purgar) { Remove-PadresVaciosSeidor (Get-IniValor $r 'general' 'ruta_datos') }
        return 0
    }
    finally { Remove-DirectorioTemporalMonitor $temp }
}

function Find-IniInstalacion {
    if ($Respuestas) { return $Respuestas }
    $junto = Join-Path $PSScriptRoot $script:IniInstalado
    if (Test-Path -LiteralPath $junto) { return $junto }
    return $null
}

function Show-VentanaDesinstalador {
    param([string]$Ini)
    $v = New-VentanaMonitor -Titulo "Uninstall - $script:Producto" -Producto $script:Producto -CarpetaMarca (Join-Path $PSScriptRoot 'branding') -TextoBoton 'Uninstall' -Subtitulo 'Uninstall' -Alto 520
    $r = Read-IniMonitor -Ruta $Ini
    $texto = New-Object System.Windows.Forms.Label
    $texto.Dock = 'Top'; $texto.AutoSize = $true; $texto.MaximumSize = New-Object System.Drawing.Size 880, 0
    $texto.Text = "This removes the service $(Get-IniValor $r 'general' 'nombre_servicio').`r`n`r`n" +
        "Data folder (database, settings, certificate, logs): $(Get-IniValor $r 'general' 'ruta_datos')"
    $borrar = New-Object System.Windows.Forms.CheckBox
    $borrar.Text = 'Also delete the data folder (database, settings, certificate, logs). This cannot be undone.'
    $borrar.AutoSize = $true; $borrar.Dock = 'Top'; $borrar.Padding = New-Object System.Windows.Forms.Padding 0, 12, 0, 0
    $v.Contenido.Controls.Add($borrar)
    $v.Contenido.Controls.Add($texto)
    $v.BotonPrincipal.Enabled = $true
    $script:v = $v; $script:borrar = $borrar; $script:IniVentana = $Ini
    $v.BotonPrincipal.Add_Click({
        $script:v.BotonPrincipal.Enabled = $false
        $script:borrar.Enabled = $false
        $script:v.BotonCerrar.Enabled = $false
        $script:Instalando = $true
        $codigo = 2
        try {
            $codigo = Invoke-DesinstalacionBackend -Ini $script:IniVentana -Purgar $script:borrar.Checked -Pinta { param($e) Add-EventoRegistro $script:v $e }
        }
        catch { Add-RegistroVentana $script:v "[error] $($_.Exception.Message)" }
        finally { $script:Instalando = $false; $script:v.BotonCerrar.Enabled = $true }
        $script:v.Aviso.Text = if ($codigo -eq 0) { 'Uninstalled.' } else { 'Uninstall did not finish. See the log.' }
    })
    $script:VentanaActiva = $true
    try {
        if ($Captura) { Save-CapturaVentana $v $Captura; return 0 }
        [void]$v.Form.ShowDialog()
        return 0
    }
    finally {
        $script:VentanaActiva = $false
        $v.Form.Dispose()
    }
}

$ini = Find-IniInstalacion
if (-not $ini -or -not (Test-Path -LiteralPath $ini)) {
    Write-Error "$script:IniInstalado not found next to the script. Run the uninstaller from the install folder, or pass -Respuestas <ini>."
    exit 1
}
if ($Silencioso) {
    exit (Invoke-DesinstalacionBackend -Ini $ini -Purgar $BorrarDatos.IsPresent -Pinta { param($e) Write-EventoPaso $e })
}
exit (Show-VentanaDesinstalador -Ini $ini)
