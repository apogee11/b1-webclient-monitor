# Construye la UI SAPUI5 (src/web) con Node 22: npm ci + npm run build -> src/web/dist.
# Si dist/ ya existe y ninguna fuente es más nueva, se reutiliza (usa -Forzar para reconstruirla).
# Devuelve la ruta de dist/.
param(
    [switch]$Forzar
)
$ErrorActionPreference = 'Stop'

$repo = Split-Path -Parent $PSScriptRoot
$ui = Join-Path $repo 'src/web'
$dist = Join-Path $ui 'dist'
$indice = Join-Path $dist 'index.html'

function Hay-Fuentes-Nuevas {
    if (-not (Test-Path $indice)) { return $true }
    $ref = (Get-Item $indice).LastWriteTime
    $fuentes = @(Get-ChildItem (Join-Path $ui 'webapp'), (Join-Path $ui 'ui5') -Recurse -File |
        Where-Object { $_.FullName -notmatch '[\\/]lib[\\/]vendor[\\/]' })
    $fuentes += Get-Item (Join-Path $ui 'package.json'), (Join-Path $ui 'package-lock.json'), (Join-Path $ui 'tsconfig.json')
    return [bool]($fuentes | Where-Object { $_.LastWriteTime -gt $ref } | Select-Object -First 1)
}

if ($Forzar -or (Hay-Fuentes-Nuevas)) {
    $nodo = (& node --version)
    if ($nodo -notmatch '^v22\.') { Write-Warning "Node 22 expected, found $nodo" }
    Push-Location $ui
    # npm escribe avisos («npm warn ...») por stderr: con 'Stop' Windows PowerShell los trata como error; se juzga por el código de salida.
    $ErrorActionPreference = 'Continue'
    try {
        npm ci
        if ($LASTEXITCODE -ne 0) { throw "npm ci failed ($LASTEXITCODE)" }
        npm run build
        if ($LASTEXITCODE -ne 0) { throw "npm run build failed ($LASTEXITCODE)" }
    }
    finally { Pop-Location; $ErrorActionPreference = 'Stop' }
    Write-Host "UI built in $dist"
}
else {
    Write-Host "UI up to date (dist/ newer than the sources): reusing $dist"
}
if (-not (Test-Path $indice)) { throw "$indice is missing after building the UI" }
$dist
