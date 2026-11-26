# Publica el detector como aplicacion .NET dependiente del framework (win-x64): SOLO ensamblados gestionados, ningun .exe ni .dll nativa.
# Se ejecuta con el dotnet.exe firmado por Microsoft del runtime privado (ver preparar-runtime.ps1).
# Salida: artifacts/detector-pkg/app/B1Monitor.Detector.dll (+ dependencias gestionadas) y SHA256SUMS-detector.txt
param(
    [string]$Configuracion = 'Release'
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'guardia-firmas.ps1')

$raiz = Split-Path -Parent $PSScriptRoot
$proyecto = Join-Path $raiz 'src/B1Monitor.Detector/B1Monitor.Detector.csproj'
$base = Join-Path $raiz 'artifacts/detector-pkg'
$salida = Join-Path $base 'app'

# Una prueba de instalacion anterior (cuentas SYSTEM/LOCAL SERVICE) pudo dejar la carpeta con una ACL que ni Administradores abre
# ("Acceso denegado"). Se intenta recuperar (takeown + icacls /reset); si no, se para con una instruccion clara.
function Test-AccesoCarpeta([string]$Ruta) {
    try { [void][System.IO.Directory]::GetFileSystemEntries($Ruta); return $true }
    catch [System.UnauthorizedAccessException] { return $false }
    catch { return $true }   # no existe u otro motivo: no es un problema de ACL
}
if (-not (Test-AccesoCarpeta $base)) {
    takeown /f $base /r /d S 2>&1 | Out-Null
    icacls $base /reset /t /c 2>&1 | Out-Null
    if (-not (Test-AccesoCarpeta $base)) {
        throw "Cannot access '$base' (broken ACL). Delete it as SYSTEM: takeown /f <carpeta> /r /d S; icacls <carpeta> /reset /t; rd /s /q <carpeta>."
    }
}

& (Join-Path $PSScriptRoot 'preparar-runtime.ps1') | Out-Host

# Se publica en una carpeta de trabajo y se vuelca con robocopy /MIR (como publish-backend.ps1): si un antivirus o un editor
# tiene abierta la carpeta de salida, borrarla fallaba con "Acceso denegado" y el empaquetado se caia.
$trabajo = Join-Path $raiz ('obj/publish-detector-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Force $trabajo | Out-Null

dotnet publish $proyecto -c $Configuracion -r win-x64 --self-contained false `
    -p:UseAppHost=false -p:DebugType=None -p:DebugSymbols=false `
    -o $trabajo
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }

New-Item -ItemType Directory -Force $salida | Out-Null
robocopy $trabajo $salida /MIR /NFL /NDL /NJH /NJS /NP /R:5 /W:2 | Out-Null
if ($LASTEXITCODE -ge 8) { throw "robocopy failed ($LASTEXITCODE)" }
Remove-Item -Recurse -Force $trabajo -ErrorAction SilentlyContinue

$dll = Join-Path $salida 'B1Monitor.Detector.dll'
if (-not (Test-Path $dll)) { throw 'B1Monitor.Detector.dll was not generated' }
if (Get-ChildItem $salida -Recurse -File -Filter *.exe) { throw 'The detector publish contains an .exe: there must be no executables of our own.' }
Assert-SinNativosSinFirma -Carpeta $salida -Etiqueta 'detector (app)'

$hash = (Get-FileHash $dll -Algorithm SHA256).Hash.ToLower()
Set-Content -Path (Join-Path $raiz 'artifacts/SHA256SUMS-detector.txt') -Value "$hash  app/B1Monitor.Detector.dll" -Encoding ascii

# Arranque con el runtime privado y el entorno limpio de variables de .NET
$dotnet = Join-Path $raiz 'artifacts/runtime/dotnet.exe'
$psi = New-Object System.Diagnostics.ProcessStartInfo
$psi.FileName = $dotnet
$psi.Arguments = '"' + $dll + '" --version'
$psi.RedirectStandardOutput = $true
$psi.UseShellExecute = $false
foreach ($v in 'DOTNET_ROOT', 'DOTNET_ROOT(x86)') { $psi.EnvironmentVariables.Remove($v) }
$p = [System.Diagnostics.Process]::Start($psi)
$version = $p.StandardOutput.ReadToEnd().Trim()
if (-not $p.WaitForExit(30000)) { $p.Kill(); throw '--version did not finish in 30 s' }
if ($p.ExitCode -ne 0) { throw "--version returned $($p.ExitCode)" }

$tam = (Get-ChildItem $salida -Recurse -File | Measure-Object Length -Sum).Sum
"OK  B1Monitor.Detector.dll  version $version  app/ {0:N1} MB ({1} ficheros, 0 .exe, 0 nativos propios)  SHA256 $hash" -f ($tam / 1MB), (Get-ChildItem $salida -Recurse -File).Count
