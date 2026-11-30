# Prepara el runtime .NET PRIVADO que lleva cada paquete (artifacts\runtime): una copia de lo minimo de "C:\Program Files\dotnet"
#   dotnet.exe + host\fxr\<v> + shared\Microsoft.NETCore.App\<v> + shared\Microsoft.AspNetCore.App\<v>
# Todo es de Microsoft y viene firmado: se verifica fichero a fichero con Get-AuthenticodeSignature (falla si algo no lo esta).
# El detector y el backend NO llevan .exe propio: se ejecutan con este dotnet.exe (ver docs\operations.md).
# Uso: .\preparar-runtime.ps1 [-Origen 'C:\Program Files\dotnet'] [-Mayor 10] [-Forzar]
param(
    [string]$Origen = (Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'dotnet'),
    [int]$Mayor = 10,
    [switch]$Forzar
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'guardia-firmas.ps1')

$raiz = Split-Path -Parent $PSScriptRoot
$salida = Join-Path $raiz 'artifacts/runtime'

function Get-UltimaVersion([string]$Carpeta) {
    $d = Get-ChildItem -LiteralPath $Carpeta -Directory | Where-Object { $_.Name -match "^$Mayor\.\d+\.\d+$" } |
        Sort-Object { [version]$_.Name } | Select-Object -Last 1
    if (-not $d) { throw "No $Mayor.x version in $Carpeta (install the .NET $Mayor runtime on this packaging machine)." }
    return $d
}

if (-not (Test-Path -LiteralPath (Join-Path $Origen 'dotnet.exe'))) { throw "$Origen\dotnet.exe not found." }
$fxr = Get-UltimaVersion (Join-Path $Origen 'host/fxr')
$core = Get-UltimaVersion (Join-Path $Origen 'shared/Microsoft.NETCore.App')
$asp = Get-UltimaVersion (Join-Path $Origen 'shared/Microsoft.AspNetCore.App')

if ((Test-Path $salida) -and -not $Forzar) {
    $marca = Join-Path $salida 'VERSION.txt'
    if ((Test-Path $marca) -and ((Get-Content $marca -Raw) -match [regex]::Escape("NETCore=$($core.Name);")) -and ((Get-Content $marca -Raw) -match [regex]::Escape("AspNetCore=$($asp.Name);"))) {
        Write-Host "OK  runtime already prepared ($($core.Name)) in $salida"
        return
    }
}
if (Test-Path $salida) { Remove-Item -Recurse -Force $salida }
New-Item -ItemType Directory -Force $salida | Out-Null
Copy-Item (Join-Path $Origen 'dotnet.exe') $salida
New-Item -ItemType Directory -Force (Join-Path $salida 'host/fxr') | Out-Null
Copy-Item $fxr.FullName (Join-Path $salida "host/fxr/$($fxr.Name)") -Recurse
foreach ($m in @(@('Microsoft.NETCore.App', $core), @('Microsoft.AspNetCore.App', $asp))) {
    New-Item -ItemType Directory -Force (Join-Path $salida "shared/$($m[0])") | Out-Null
    Copy-Item $m[1].FullName (Join-Path $salida "shared/$($m[0])/$($m[1].Name)") -Recurse
}

# createdump.exe (volcados de memoria ante un fallo del runtime) no hace falta y es un .exe mas que un antivirus podria mirar: fuera.
# Asi el UNICO .exe del paquete es dotnet.exe.
Get-ChildItem (Join-Path $salida 'shared') -Recurse -Filter createdump.exe | Remove-Item -Force

# Todo lo copiado debe ser binario firmado por Microsoft (ni un solo fichero nativo sin firma)
Assert-SinNativosSinFirma -Carpeta $salida -Etiqueta 'runtime privado'
$pes = @(Get-ChildItem $salida -Recurse -File | Where-Object { Test-EsPE $_.FullName })
$sinFirma = @($pes | Where-Object { $_.Extension -in '.exe', '.dll' } | Where-Object { (Get-AuthenticodeSignature $_.FullName).Status -ne 'Valid' -and -not (Test-EsGestionado $_.FullName) })
if ($sinFirma.Count -gt 0) { throw "Unsigned native binaries in the runtime: $($sinFirma.Name -join ', ')" }

Set-Content -Path (Join-Path $salida 'VERSION.txt') -Encoding ascii -Value "NETCore=$($core.Name);AspNetCore=$($asp.Name);host=$($fxr.Name);origen=$Origen;"
$tam = (Get-ChildItem $salida -Recurse -File | Measure-Object Length -Sum).Sum
"OK  runtime privado {0}  ({1:N0} ficheros, {2:N1} MB, {3} binarios PE firmados por Microsoft)" -f $core.Name, (Get-ChildItem $salida -Recurse -File).Count, ($tam / 1MB), $pes.Count
