# Guardia de firmas del empaquetado (se carga con:  . (Join-Path $PSScriptRoot 'guardia-firmas.ps1')).
# Regla del producto: NINGUN ejecutable ni biblioteca NATIVA que no lleve firma valida de Microsoft puede llegar a un paquete.
#  - Ensamblados gestionados (.dll de .NET, incluidos los propios B1Monitor.*.dll y los de NuGet): permitidos sin firma; no son
#    codigo nativo ni ejecutables (los carga el dotnet.exe de Microsoft).
#  - Todo lo demas que sea un ejecutable de Windows (PE: .exe, .dll nativa, .sys, .ocx, .node...) debe tener Authenticode 'Valid'
#    y firmante "O=Microsoft Corporation". Eso deja dentro solo el runtime de .NET copiado de Microsoft (dotnet.exe, hostfxr.dll,
#    coreclr.dll, ...).
#  - Ningun .exe que no sea del runtime de Microsoft (la regla anterior ya lo exige: un .exe propio sin firma fallaria).


function Test-EsPE {
    param([string]$Ruta)
    $fs = [System.IO.File]::OpenRead($Ruta)
    try {
        if ($fs.Length -lt 64) { return $false }
        $b = New-Object byte[] 2
        [void]$fs.Read($b, 0, 2)
        return ($b[0] -eq 0x4D -and $b[1] -eq 0x5A)      # "MZ"
    }
    finally { $fs.Dispose() }
}

function Test-EsGestionado {
    param([string]$Ruta)
    try { [void][System.Reflection.AssemblyName]::GetAssemblyName($Ruta); return $true } catch { return $false }
}

# Devuelve la lista de infracciones (objetos con Ruta y Motivo) de una carpeta; vacia si todo cumple.
function Get-InfraccionesFirma {
    param([Parameter(Mandatory)][string]$Carpeta)
    $base = (Resolve-Path -LiteralPath $Carpeta).Path.TrimEnd('\') + '\'
    $res = New-Object System.Collections.ArrayList
    foreach ($f in Get-ChildItem -LiteralPath $Carpeta -Recurse -File -Force) {
        if (-not (Test-EsPE $f.FullName)) { continue }
        $rel = $f.FullName.Substring($base.Length)
        $gestionado = ($f.Extension -ne '.exe') -and (Test-EsGestionado $f.FullName)
        if ($gestionado) { continue }
        $sig = Get-AuthenticodeSignature -FilePath $f.FullName
        $firmante = if ($sig.SignerCertificate) { $sig.SignerCertificate.Subject } else { '' }
        if ($sig.Status -ne 'Valid') {
            [void]$res.Add([pscustomobject]@{ Ruta = $rel; Motivo = "binario nativo sin firma valida (estado $($sig.Status))" })
        }
        elseif ($firmante -notmatch 'O=Microsoft Corporation') {
            [void]$res.Add([pscustomobject]@{ Ruta = $rel; Motivo = "firmado por otro que no es Microsoft ($firmante)" })
        }
    }
    return , @($res)
}

# Falla (excepcion) si la carpeta incumple la regla. $Etiqueta solo sirve para el mensaje.
function Assert-SinNativosSinFirma {
    param([Parameter(Mandatory)][string]$Carpeta, [string]$Etiqueta = $Carpeta)
    $inf = Get-InfraccionesFirma -Carpeta $Carpeta
    if ($inf.Count -gt 0) {
        $lista = ($inf | Select-Object -First 15 | ForEach-Object { "  - $($_.Ruta): $($_.Motivo)" }) -join "`n"
        throw "SIGNATURE GUARD: $Etiqueta contains $($inf.Count) executable(s) or native librar(ies) without a Microsoft signature:`n$lista"
    }
}

# Comprueba el contenido real de un zip: lo extrae a una carpeta temporal propia, aplica la guardia y la borra.
function Assert-ZipSinNativosSinFirma {
    param([Parameter(Mandatory)][string]$Zip)
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $tmp = Join-Path ([System.IO.Path]::GetTempPath()) ('guardia-zip-' + [guid]::NewGuid().ToString('N'))
    try {
        [System.IO.Compression.ZipFile]::ExtractToDirectory($Zip, $tmp)
        Assert-SinNativosSinFirma -Carpeta $tmp -Etiqueta (Split-Path -Leaf $Zip)
        $pes = @(Get-ChildItem -LiteralPath $tmp -Recurse -File | Where-Object { Test-EsPE $_.FullName })
        $exes = @($pes | Where-Object { $_.Extension -eq '.exe' } | ForEach-Object { $_.FullName.Substring($tmp.Length + 1) })
        return [pscustomobject]@{ Ejecutables = $exes; BinariosPE = $pes.Count }
    }
    finally { Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue }
}
