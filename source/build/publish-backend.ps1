# Publica el backend como aplicacion .NET dependiente del framework (win-x64) junto a la carpeta dist/ de la UI:
# SOLO ensamblados gestionados, ningun .exe ni .dll nativa. Se ejecuta con el dotnet.exe firmado por Microsoft (preparar-runtime.ps1).
# Salida: artifacts/backend/app/B1Monitor.Backend.dll + app/dist/ + SHA256SUMS-backend.txt
param(
    [string]$Configuracion = 'Release',
    [switch]$ForzarUi,
    [string]$Salida
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'guardia-firmas.ps1')

$raiz = Split-Path -Parent $PSScriptRoot
$proyecto = Join-Path $raiz 'src/B1Monitor.Backend/B1Monitor.Backend.csproj'
$base = if ($Salida) { $Salida } else { Join-Path $raiz 'artifacts/backend' }
$salida = Join-Path $base 'app'

& (Join-Path $PSScriptRoot 'preparar-runtime.ps1') | Out-Host
$distUi = & (Join-Path $PSScriptRoot 'build-ui.ps1') -Forzar:$ForzarUi | Select-Object -Last 1

# Se publica en una carpeta de trabajo y se vuelca a la salida con robocopy /MIR: asi un editor o antivirus que tenga
# abierta la carpeta de salida (Acceso denegado al borrarla) no impide la publicacion.
$trabajo = Join-Path $raiz ('obj/publish-backend-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Force $trabajo | Out-Null

dotnet publish $proyecto -c $Configuracion -r win-x64 --self-contained false `
    -p:UseAppHost=false -p:DebugType=None -p:DebugSymbols=false `
    -o $trabajo
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }

# Los ficheros sueltos que deje la publicacion web (web.config...) no forman parte del entregable
Get-ChildItem $trabajo -File | Where-Object { $_.Name -eq 'web.config' } | Remove-Item -Force
Copy-Item -Recurse -Force $distUi (Join-Path $trabajo 'dist')

New-Item -ItemType Directory -Force $salida | Out-Null
robocopy $trabajo $salida /MIR /NFL /NDL /NJH /NJS /NP /R:5 /W:2 | Out-Null
if ($LASTEXITCODE -ge 8) { throw "robocopy failed ($LASTEXITCODE)" }
Remove-Item -Recurse -Force $trabajo -ErrorAction SilentlyContinue # si algo la tiene abierta se queda en obj/ (ignorada por git)
# limpia restos de la publicacion anterior autocontenida (B1Monitor.Backend.exe en artifacts/backend)
Get-ChildItem $base -File -ErrorAction SilentlyContinue | Remove-Item -Force

$dll = Join-Path $salida 'B1Monitor.Backend.dll'
if (-not (Test-Path $dll)) { throw 'B1Monitor.Backend.dll was not generated' }
if (Get-ChildItem $salida -Recurse -File -Filter *.exe) { throw 'The backend publish contains an .exe: there must be no executables of our own.' }
if (-not (Test-Path (Join-Path $salida 'dist/index.html'))) { throw 'dist/index.html is missing from the output' }
Assert-SinNativosSinFirma -Carpeta $salida -Etiqueta 'backend (app)'

$hash = (Get-FileHash $dll -Algorithm SHA256).Hash.ToLower()
Set-Content -Path (Join-Path $raiz 'artifacts/SHA256SUMS-backend.txt') -Value "$hash  app/B1Monitor.Backend.dll" -Encoding ascii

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

$tamDist = (Get-ChildItem (Join-Path $salida 'dist') -Recurse -File | Measure-Object Length -Sum).Sum
$tam = (Get-ChildItem $salida -Recurse -File | Measure-Object Length -Sum).Sum
"OK  B1Monitor.Backend.dll  version $version  app/ {0:N1} MB (dist/ {1:N1} MB; 0 .exe, 0 nativos propios)  SHA256 $hash" -f ($tam / 1MB), ($tamDist / 1MB)
