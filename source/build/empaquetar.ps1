# Genera los dos paquetes (zip) en artifacts/: backend y services, mas SHA256SUMS.txt global.
# Publica antes los ensamblados (publish-backend.ps1 y publish-detector.ps1, que preparan tambien el runtime privado) salvo con
# -SinPublicar (reutiliza artifacts/). Los zips llevan los ficheros en la raiz (sin carpeta contenedora) y nombres con '/'.
#
# Contenido de cada zip:  app\ (ensamblados gestionados + dist\ en el backend), runtime\ (dotnet.exe y bibliotecas de Microsoft, todo
# firmado), scripts de instalar/desinstalar, comun.ps1, verify-install.ps1, branding\, LEEME.txt y SHA256SUMS.txt.
# GUARDIA: el empaquetado FALLA si algun zip contiene un .exe o una biblioteca nativa sin firma valida de Microsoft.
param(
    [switch]$SinPublicar,
    [switch]$ForzarUi,
    [string]$Configuracion = 'Release'
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
. (Join-Path $PSScriptRoot 'guardia-firmas.ps1')

$raiz = Split-Path -Parent $PSScriptRoot
$artifacts = Join-Path $raiz 'artifacts'
$instaladores = Join-Path (Split-Path -Parent $raiz) 'installer'
$branding = Join-Path $instaladores 'lib\assets'
$utf8SinBom = New-Object System.Text.UTF8Encoding($false)

if (-not $SinPublicar) {
    & (Join-Path $PSScriptRoot 'publish-backend.ps1') -Configuracion $Configuracion -ForzarUi:$ForzarUi | Out-Host
    & (Join-Path $PSScriptRoot 'publish-detector.ps1') -Configuracion $Configuracion | Out-Host
}
else {
    & (Join-Path $PSScriptRoot 'preparar-runtime.ps1') | Out-Host
}

$runtime = Join-Path $artifacts 'runtime'
$appBackend = Join-Path $artifacts 'backend/app'
$appDetector = Join-Path $artifacts 'detector-pkg/app'
$dllBackend = Join-Path $appBackend 'B1Monitor.Backend.dll'
$dllDetector = Join-Path $appDetector 'B1Monitor.Detector.dll'
foreach ($f in $dllBackend, $dllDetector, (Join-Path $appBackend 'dist/index.html'), (Join-Path $runtime 'dotnet.exe')) {
    if (-not (Test-Path $f)) { throw "${f} is missing: run without -SinPublicar" }
}
Assert-SinNativosSinFirma -Carpeta $appBackend -Etiqueta 'backend (app)'
Assert-SinNativosSinFirma -Carpeta $appDetector -Etiqueta 'detector (app)'
Assert-SinNativosSinFirma -Carpeta $runtime -Etiqueta 'runtime privado'

function Get-VersionApp([string]$Dll) {
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = (Join-Path $runtime 'dotnet.exe')
    $psi.Arguments = '"' + $Dll + '" --version'
    $psi.RedirectStandardOutput = $true
    $psi.UseShellExecute = $false
    foreach ($v in 'DOTNET_ROOT', 'DOTNET_ROOT(x86)') { $psi.EnvironmentVariables.Remove($v) }
    $p = [System.Diagnostics.Process]::Start($psi)
    $salida = $p.StandardOutput.ReadToEnd().Trim()
    if (-not $p.WaitForExit(30000)) { $p.Kill(); throw "$Dll --version did not finish in 30 s" }
    if ($p.ExitCode -ne 0) { throw "$Dll --version returned $($p.ExitCode)" }
    $salida
}

# La version es la de los ensamblados (Directory.Build.props); ambos deben coincidir
$version = Get-VersionApp $dllBackend
if ($version -notmatch '^\d+\.\d+\.\d+([-+][0-9A-Za-z.-]+)?$') { throw "Unexpected version format: '$version'" }
$versionDetector = Get-VersionApp $dllDetector
if ($version -ne $versionDetector) { throw "The assemblies have different versions: backend $version, detector $versionDetector" }

$trabajo = Join-Path $raiz ('obj/empaquetar-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Force $trabajo | Out-Null

function New-Paquete([string]$Nombre, [string]$App, [string[]]$Scripts, [string]$ScriptPrincipal, [string]$Ejemplo) {
    $carpeta = Join-Path $trabajo $Nombre
    New-Item -ItemType Directory -Force $carpeta | Out-Null
    Copy-Item -Recurse $App (Join-Path $carpeta 'app')
    Copy-Item -Recurse $runtime (Join-Path $carpeta 'runtime')
    Remove-Item (Join-Path $carpeta 'runtime/VERSION.txt') -Force -ErrorAction SilentlyContinue
    foreach ($s in $Scripts) {
        $origen = Join-Path $instaladores $s
        if (-not (Test-Path -LiteralPath $origen)) { $origen = Join-Path $instaladores "lib\$s" }
        Copy-Item $origen $carpeta
    }
    Copy-Item (Join-Path $instaladores 'lib\comun.ps1') $carpeta
    Copy-Item (Join-Path $instaladores 'verify-install.ps1') $carpeta
    Copy-Item -Recurse $branding (Join-Path $carpeta 'branding')

    $leeme = @(
        'Seidor B1 Web Client Monitor - paquete sin ejecutables propios (solo ensamblados .NET + el runtime firmado por Microsoft).',
        '',
        '1. Abra PowerShell como administrador y situese en esta carpeta.',
        '2. Desbloquee los ficheros: Get-ChildItem -Recurse . | Unblock-File',
        "3. Instale (desatendido, sin ventana):  powershell -ExecutionPolicy Bypass -File .\$ScriptPrincipal $Ejemplo",
        '   Sin parametros abre una ventana. Mas opciones y codigos de salida: docs\operations.md (en el repositorio).',
        '4. Verifique:  powershell -ExecutionPolicy Bypass -File .\verify-install.ps1'
    ) -join "`r`n"
    [System.IO.File]::WriteAllText((Join-Path $carpeta 'LEEME.txt'), $leeme + "`r`n", $utf8SinBom)

    $base = (Resolve-Path $carpeta).Path.TrimEnd('\') + '\'
    $lineas = Get-ChildItem $carpeta -Recurse -File | Sort-Object FullName | ForEach-Object {
        $rel = $_.FullName.Substring($base.Length).Replace('\', '/')
        '{0}  {1}' -f (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLower(), $rel
    }
    [System.IO.File]::WriteAllText((Join-Path $carpeta 'SHA256SUMS.txt'), (($lineas -join "`n") + "`n"), $utf8SinBom)

    $zip = Join-Path $artifacts "$Nombre-$version.zip"
    if (Test-Path $zip) { Remove-Item -Force $zip }
    $archivo = [System.IO.Compression.ZipFile]::Open($zip, 'Create')
    try {
        foreach ($f in Get-ChildItem $carpeta -Recurse -File | Sort-Object FullName) {
            $rel = $f.FullName.Substring($base.Length).Replace('\', '/')
            [void][System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archivo, $f.FullName, $rel, 'Optimal')
        }
    } finally { $archivo.Dispose() }

    # GUARDIA sobre el zip ya generado: ni un .exe ni una dll nativa que no sea de Microsoft y este firmada
    $r = Assert-ZipSinNativosSinFirma -Zip $zip
    $permitidos = @('runtime/dotnet.exe')          # el unico .exe del paquete: el muxer de .NET firmado por Microsoft
    foreach ($e in $r.Ejecutables) {
        $rel = $e.Replace('\', '/')
        if (-not ($permitidos | Where-Object { $rel -like $_ })) { throw "SIGNATURE GUARD: $Nombre contains the disallowed executable '$rel'." }
    }
    Write-Host ("OK  signature guard {0}: {1} PE binaries, executables: {2}; none without a Microsoft signature" -f (Split-Path -Leaf $zip), $r.BinariosPE, ($r.Ejecutables -join ', '))
    $zip
}

try {
    New-Item -ItemType Directory -Force $artifacts | Out-Null
    $zipBackend = New-Paquete 'seidor-sbo-webclient-monitor-central-server' $appBackend @(
        'seidor-sbo-webclient-monitor-central-server.ps1', 'seidor-sbo-webclient-monitor-central-server-uninstall.ps1') 'seidor-sbo-webclient-monitor-central-server.ps1' '-Silencioso'
    $zipServices = New-Paquete 'seidor-sbo-webclient-monitor-services' $appDetector @(
        'seidor-sbo-webclient-monitor-services.ps1', 'seidor-sbo-webclient-monitor-services-uninstall.ps1') 'seidor-sbo-webclient-monitor-services.ps1' '-Backend https://servidor-central:8899'

    $global = foreach ($z in $zipBackend, $zipServices) {
        '{0}  {1}' -f (Get-FileHash $z -Algorithm SHA256).Hash.ToLower(), (Split-Path -Leaf $z)
    }
    [System.IO.File]::WriteAllText((Join-Path $artifacts 'SHA256SUMS.txt'), (($global -join "`n") + "`n"), $utf8SinBom)
} finally {
    Remove-Item -Recurse -Force $trabajo -ErrorAction SilentlyContinue
}

foreach ($z in $zipBackend, $zipServices) { "OK  {0}  {1:N1} MB" -f (Split-Path -Leaf $z), ((Get-Item $z).Length / 1MB) }
"OK  SHA256SUMS.txt  version $version"
$global:LASTEXITCODE = 0 # robocopy devuelve 1 al copiar con exito
