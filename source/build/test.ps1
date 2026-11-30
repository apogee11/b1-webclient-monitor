# Ejecuta las pruebas. Por defecto excluye las reales (Real=admin); -Real ejecuta SOLO esas (consola de Administrador).
param([switch]$Real, [string]$Configuracion = 'Release')
$ErrorActionPreference = 'Stop'
Set-Location (Split-Path -Parent $PSScriptRoot)
$filtro = if ($Real) { 'Real=admin' } else { 'Real!=admin' }
dotnet test B1Monitor.sln -c $Configuracion --nologo --filter $filtro
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
