# Compila toda la solución (Release por defecto). Uso: .\build.ps1 [-Configuracion Debug]
param([string]$Configuracion = 'Release')
$ErrorActionPreference = 'Stop'
Set-Location (Split-Path -Parent $PSScriptRoot)
dotnet build B1Monitor.sln -c $Configuracion --nologo
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
