# Genera release\: lo que los instaladores usan desde un clon del repositorio (sin SDK ni Node en los servidores).
#   release\backend\app   ensamblados gestionados del servidor central + dist\ (UI web)
#   release\detector\app  ensamblados gestionados del detector
#   release\runtime       runtime .NET privado compartido (dotnet.exe y bibliotecas, todo firmado por Microsoft)
# Reutiliza publish-backend.ps1, publish-detector.ps1 (que preparan el runtime) y guardia-firmas.ps1. Hay que volver a lanzarlo y
# commitear release\ cada vez que cambie el codigo. Necesita el SDK de .NET 10 y Node, pero solo en la maquina que compila.
param([string]$Configuracion = 'Release', [switch]$ForzarUi)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'guardia-firmas.ps1')

$raiz = Split-Path -Parent $PSScriptRoot
$artifacts = Join-Path $raiz 'artifacts'
$release = Join-Path (Split-Path -Parent $raiz) 'release'

& (Join-Path $PSScriptRoot 'publish-backend.ps1') -Configuracion $Configuracion -ForzarUi:$ForzarUi | Out-Host
& (Join-Path $PSScriptRoot 'publish-detector.ps1') -Configuracion $Configuracion | Out-Host

foreach ($par in @(@('backend\app', 'backend\app'), @('detector-pkg\app', 'detector\app'), @('runtime', 'runtime'))) {
    & robocopy (Join-Path $artifacts $par[0]) (Join-Path $release $par[1]) /MIR /NFL /NDL /NJH /NJS /NP /R:5 /W:2 | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "robocopy failed ($LASTEXITCODE)" }
}
Remove-Item -LiteralPath (Join-Path $release 'runtime\VERSION.txt') -Force -ErrorAction SilentlyContinue

# Guardia: ni un .exe propio ni una dll nativa sin firma de Microsoft; unico .exe = runtime\dotnet.exe; ningun fichero de 100 MB o mas
Assert-SinNativosSinFirma -Carpeta $release -Etiqueta 'release'
$exes = @(Get-ChildItem -LiteralPath $release -Recurse -File -Filter *.exe | ForEach-Object { $_.FullName.Substring($release.Length + 1) })
if ($exes.Count -ne 1 -or $exes[0] -ne 'runtime\dotnet.exe') { throw "SIGNATURE GUARD: unexpected executables in release: $($exes -join ', ')" }
$grandes = @(Get-ChildItem -LiteralPath $release -Recurse -File | Where-Object { $_.Length -ge 100MB })
if ($grandes.Count -gt 0) { throw "Files of 100 MB or more (GitHub limit): $($grandes.FullName -join ', ')" }
$todos = @(Get-ChildItem -LiteralPath $release -Recurse -File)
"OK  release\ {0:N1} MB, {1} files, largest {2:N1} MB" -f (($todos | Measure-Object Length -Sum).Sum / 1MB), $todos.Count, (($todos | Measure-Object Length -Maximum).Maximum / 1MB)
$global:LASTEXITCODE = 0 # robocopy returns 1 when it copied files
