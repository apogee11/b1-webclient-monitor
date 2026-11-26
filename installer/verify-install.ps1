#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Checks, after install (or at any time), that the Backend and/or Detector of Seidor B1 Web Client Monitor work.
.DESCRIPTION
    Built for agents and automation: no questions, read-only (changes nothing, spends no enrollment codes), a readable summary
    with one [OK]/[WARN]/[FAIL] line per check, and an exit code:
        0  all good (WARN does not fail)        1  some check failed        2  nothing to verify / invalid arguments
    Reads the respuestas-instalacion.ini each installer left (paths, ports, service name) and checks:
      Backend : scheduled task running (and its dotnet.exe process), port listening, GET /api/status, /api/version, UI at / (dist), /api/docs,
                served certificate fingerprint, and (with -EsperarDetector) that at least one detector shows as 'up' sending events.
      Detector: scheduled task running (and its dotnet.exe process), local API /api/health, the assembly 'status' (push to
                backend: last successful send), no drops, and the MODE: in log mode (default) the task runs as
                LOCAL SERVICE (not SYSTEM or administrator), opens no raw sockets (/api/status: sniffer=false, no sockets) and follows the
                Web Client perf-trace logs; with the sniffer it requires SYSTEM and at least one open socket. It does not require
                Administrator or SYSTEM from the DETECTOR in log mode (this script does run as Administrator because it reads the task and the token).
      Both    : the product has NO .exe of its own (it runs with the Microsoft-signed dotnet.exe of the private runtime): it checks
                that in the install folder the only .exe is runtime\dotnet.exe and that every native executable carries a valid
                Microsoft signature.
    Without -Rol it verifies whatever is installed in the default paths (or the ones given).
.PARAMETER Rol
    auto (default) | backend | detector | ambos.
.PARAMETER RespuestasBackend
    Path of the Backend respuestas-instalacion.ini. Default: <Program Files>\Seidor\B1WebClientMonitor\ServidorCentral\respuestas-instalacion.ini
.PARAMETER RespuestasDetector
    Same for the Detector. Default: <Program Files>\Seidor\B1WebClientMonitor\Detector\respuestas-instalacion.ini
.PARAMETER EsperarSegundos
    Maximum time (default 90) to wait for the detector->backend push to be active before calling it failed.
.PARAMETER SinEmpuje
    Does not require the detector to have already sent events to the backend (only that the service and its local API answer).
.PARAMETER Json
    In addition to the summary, writes a final JSON line {ok, fallos, avisos, comprobaciones[]}.
.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File .\verify-install.ps1 -Rol ambos ; echo $LASTEXITCODE
#>
[CmdletBinding()]
param(
    [ValidateSet('auto', 'backend', 'detector', 'ambos')][string]$Rol = 'auto',
    [string]$RespuestasBackend,
    [string]$RespuestasDetector,
    [int]$EsperarSegundos = 90,
    [switch]$SinEmpuje,
    [switch]$Json
)
$ErrorActionPreference = 'Stop'
$pf = [Environment]::GetFolderPath('ProgramFiles')
if (-not $RespuestasBackend) { $RespuestasBackend = Join-Path $pf 'Seidor\B1WebClientMonitor\ServidorCentral\respuestas-instalacion.ini' }
if (-not $RespuestasDetector) { $RespuestasDetector = Join-Path $pf 'Seidor\B1WebClientMonitor\Detector\respuestas-instalacion.ini' }

$script:Res = New-Object System.Collections.ArrayList
function Add-Chequeo {
    param([string]$Nivel, [string]$Nombre, [string]$Detalle)
    [void]$script:Res.Add([pscustomobject]@{ nivel = $Nivel; nombre = $Nombre; detalle = $Detalle })
    $color = switch ($Nivel) { 'OK' { 'Green' } 'WARN' { 'Yellow' } default { 'Red' } }
    Write-Host ('[{0}] {1}: {2}' -f $Nivel, $Nombre, $Detalle) -ForegroundColor $color
}

function Read-Ini {
    param([string]$Ruta)
    $r = @{}
    $sec = ''
    foreach ($l in [System.IO.File]::ReadAllLines($Ruta, [System.Text.Encoding]::UTF8)) {
        $t = $l.Trim().TrimStart([char]0xFEFF)
        if ($t.Length -eq 0 -or $t[0] -eq ';' -or $t[0] -eq '#') { continue }
        if ($t[0] -eq '[' -and $t.EndsWith(']')) { $sec = $t.Substring(1, $t.Length - 2).ToLowerInvariant(); continue }
        $i = $t.IndexOf('=')
        if ($i -gt 0) { $r["$sec.$($t.Substring(0, $i).Trim().ToLowerInvariant())"] = $t.Substring($i + 1).Trim() }
    }
    return $r
}

# GET with a timeout. The Backend certificate is self-signed and queried over loopback: it is accepted and its fingerprint recorded.
$script:Huella = $null
function Invoke-Get {
    param([string]$Url, [hashtable]$Cabeceras = @{}, [int]$TimeoutMs = 8000)
    [System.Net.ServicePointManager]::SecurityProtocol = [System.Net.SecurityProtocolType]::Tls12
    [System.Net.ServicePointManager]::ServerCertificateValidationCallback = {
        param($s, $cert, $chain, $err)
        if ($cert) { $script:Huella = (New-Object System.Security.Cryptography.X509Certificates.X509Certificate2 $cert).GetCertHashString('SHA256') }
        $true
    }
    $req = [System.Net.HttpWebRequest]::Create($Url)
    $req.Timeout = $TimeoutMs; $req.ReadWriteTimeout = $TimeoutMs; $req.Method = 'GET'
    foreach ($k in $Cabeceras.Keys) { $req.Headers.Add($k, $Cabeceras[$k]) }
    try {
        $resp = $req.GetResponse()
    }
    catch [System.Net.WebException] {
        if ($_.Exception.Response) { $resp = $_.Exception.Response }
        else { return [pscustomobject]@{ Estado = 0; Cuerpo = ''; Error = $_.Exception.Message } }
    }
    try {
        $sr = New-Object System.IO.StreamReader($resp.GetResponseStream(), [System.Text.Encoding]::UTF8)
        $cuerpo = $sr.ReadToEnd(); $sr.Dispose()
        return [pscustomobject]@{ Estado = [int]$resp.StatusCode; Cuerpo = $cuerpo; Error = $null }
    }
    finally { $resp.Close() }
}

function Invoke-Exe {
    param([string]$Exe, [string[]]$Argumentos)
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $Exe
    $psi.Arguments = (($Argumentos | ForEach-Object { if ($_ -match '[\s"]') { '"' + ($_ -replace '"', '\"') + '"' } else { $_ } }) -join ' ')
    $psi.UseShellExecute = $false; $psi.CreateNoWindow = $true
    $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $true
    $psi.StandardOutputEncoding = [System.Text.Encoding]::UTF8
    $p = [System.Diagnostics.Process]::Start($psi)
    $err = $p.StandardError.ReadToEndAsync()
    $out = $p.StandardOutput.ReadToEnd()
    if (-not $p.WaitForExit(60000)) { try { $p.Kill() } catch { }; return [pscustomobject]@{ Codigo = -1; Salida = $out } }
    [void]$err.GetAwaiter().GetResult()
    return [pscustomobject]@{ Codigo = $p.ExitCode; Salida = $out }
}

function Get-EstadoTarea {
    param([string]$Nombre)
    try {
        $s = New-Object -ComObject 'Schedule.Service'
        $s.Connect()
        return $s.GetFolder('\').GetTask($Nombre)
    }
    catch { return $null }
}

# Los "servicios" del producto son tareas programadas que lanzan runtime\dotnet.exe con el ensamblado del producto.
function Test-ServicioEnEjecucion {
    param([string]$Nombre, [string]$Etiqueta, [string]$Inst, [string]$Dll)
    $t = Get-EstadoTarea $Nombre
    if (-not $t) { Add-Chequeo 'FAIL' "$Etiqueta/task" "The scheduled task $Nombre is not installed."; return $false }
    $xml = [string]$t.Xml
    if ($xml -notmatch '<BootTrigger>') { Add-Chequeo 'WARN' "$Etiqueta/task" "The task $Nombre has no machine-startup trigger." }
    if ($t.State -ne 4) { Add-Chequeo 'FAIL' "$Etiqueta/task" "$Nombre is in state $($t.State) (expected 4 = running). Last result: $($t.LastTaskResult)."; return $false }
    Add-Chequeo 'OK' "$Etiqueta/task" "$Nombre running (starts with the machine)."
    # el proceso: dotnet.exe del runtime privado ejecutando el ensamblado del producto
    $nombreDll = Split-Path $Dll -Leaf
    $proc = @(Get-CimInstance Win32_Process -Filter "Name='dotnet.exe'" -ErrorAction SilentlyContinue | Where-Object { $_.CommandLine -and $_.CommandLine.Contains($nombreDll) })
    if ($proc.Count -eq 0) { Add-Chequeo 'FAIL' "$Etiqueta/process" "No dotnet.exe is running $nombreDll."; return $false }
    $esperado = Join-Path $Inst 'runtime\dotnet.exe'
    if ($proc[0].ExecutablePath -and $proc[0].ExecutablePath -ne $esperado) { Add-Chequeo 'WARN' "$Etiqueta/process" "The process (PID $($proc[0].ProcessId)) runs from $($proc[0].ExecutablePath), not from the private runtime $esperado." }
    else { Add-Chequeo 'OK' "$Etiqueta/process" "PID $($proc[0].ProcessId): $($proc[0].ExecutablePath) $nombreDll." }
    return $true
}

# Solo ejecutables firmados por Microsoft (dotnet.exe) y ningun .exe propio en la instalacion.
function Test-FirmasInstalacion {
    param([string]$Inst, [string]$Etiqueta)
    $fallo = $false
    $exes = @(Get-ChildItem -LiteralPath $Inst -Recurse -File -Filter *.exe -ErrorAction SilentlyContinue)
    # se compara por el final de la ruta: con rutas cortas 8.3 (ADMINI~1) FullName sale con el nombre largo y no empieza por $Inst
    $ajenos = @($exes | Where-Object { -not $_.FullName.EndsWith('\runtime\dotnet.exe', [StringComparison]::OrdinalIgnoreCase) -and $_.Name -ne 'createdump.exe' })
    if ($ajenos.Count -gt 0) { Add-Chequeo 'FAIL' "$Etiqueta/exe" ("Unexpected executables: " + (($ajenos | ForEach-Object { $_.FullName }) -join ', ')); $fallo = $true }
    $dn = Join-Path $Inst 'runtime\dotnet.exe'
    $sig = Get-AuthenticodeSignature -FilePath $dn -ErrorAction SilentlyContinue
    if ($sig -and $sig.Status -eq 'Valid' -and $sig.SignerCertificate.Subject -match 'O=Microsoft Corporation') { Add-Chequeo 'OK' "$Etiqueta/signature" "runtime\dotnet.exe: valid Microsoft signature." }
    else { Add-Chequeo 'FAIL' "$Etiqueta/signature" "runtime\dotnet.exe has no valid Microsoft signature ($($sig.Status))."; $fallo = $true }
    $malos = @(Get-ChildItem -LiteralPath (Join-Path $Inst 'runtime') -Recurse -File -ErrorAction SilentlyContinue | Where-Object { $_.Extension -in '.dll', '.exe' } | ForEach-Object {
        $s = Get-AuthenticodeSignature -FilePath $_.FullName -ErrorAction SilentlyContinue
        if (-not $s -or $s.Status -ne 'Valid' -or $s.SignerCertificate.Subject -notmatch 'O=Microsoft Corporation') { $_.Name }
    })
    if ($malos.Count -gt 0) { Add-Chequeo 'FAIL' "$Etiqueta/signature" ("Runtime files without a valid Microsoft signature: " + (($malos | Select-Object -First 5) -join ', ')); $fallo = $true }
    else { Add-Chequeo 'OK' "$Etiqueta/signature" 'All executables and native libraries of the private runtime carry a valid Microsoft signature.' }
    return (-not $fallo)
}

# ------------------------------------------------------------------------------------------ Backend
function Test-Backend {
    param([string]$IniRuta)
    $i = Read-Ini $IniRuta
    $svc = $i['general.nombre_servicio']; $puerto = [int]$i['servidor.puerto']; $inst = $i['general.ruta_instalacion']; $datos = $i['general.ruta_datos']
    Add-Chequeo 'OK' 'backend/answers' "$IniRuta (task $svc, port $puerto)."
    $ok = Test-ServicioEnEjecucion $svc 'backend' $inst (Join-Path $inst 'app\B1Monitor.Backend.dll')
    if (-not (Test-FirmasInstalacion $inst 'backend')) { $ok = $false }
    $esc = @(Get-NetTCPConnection -State Listen -LocalPort $puerto -ErrorAction SilentlyContinue)
    if ($esc.Count -gt 0) { Add-Chequeo 'OK' 'backend/port' "TCP $puerto listening." } else { Add-Chequeo 'FAIL' 'backend/port' "Nothing is listening on TCP $puerto."; $ok = $false }
    if (-not $esc) { return $false }

    $base = $null
    foreach ($esquema in 'https', 'http') {
        $r = Invoke-Get "${esquema}://127.0.0.1:$puerto/api/status"
        if ($r.Estado -eq 200) { $base = "${esquema}://127.0.0.1:$puerto"; break }
    }
    if (-not $base) { Add-Chequeo 'FAIL' 'backend/api' "GET /api/status did not return 200 over https or http on 127.0.0.1:$puerto ($($r.Error))."; return $false }
    Add-Chequeo 'OK' 'backend/api' "GET $base/api/status -> 200."
    if ($script:Huella) { Add-Chequeo 'OK' 'backend/certificate' "Served SHA-256 fingerprint: $($script:Huella.ToLowerInvariant())." }
    $v = Invoke-Get "$base/api/version"
    if ($v.Estado -eq 200) { Add-Chequeo 'OK' 'backend/version' ($v.Cuerpo -replace '\s+', ' ') } else { Add-Chequeo 'FAIL' 'backend/version' "GET /api/version -> $($v.Estado)."; $ok = $false }
    $ui = Invoke-Get "$base/"
    if ($ui.Estado -eq 200 -and $ui.Cuerpo -match '<html|<!DOCTYPE|<script') { Add-Chequeo 'OK' 'backend/ui' 'GET / serves the UI (dist).' } else { Add-Chequeo 'FAIL' 'backend/ui' "GET / -> $($ui.Estado): the UI is not served (is dist\ missing from the install?)."; $ok = $false }
    $d = Invoke-Get "$base/api/docs"
    if ($d.Estado -eq 200) { Add-Chequeo 'OK' 'backend/docs' 'GET /api/docs -> 200.' } else { Add-Chequeo 'WARN' 'backend/docs' "GET /api/docs -> $($d.Estado)." }
    if ($inst -and (Test-Path -LiteralPath (Join-Path $inst 'app\dist\index.html'))) { Add-Chequeo 'OK' 'backend/dist' 'app\dist\index.html present in the install.' } else { Add-Chequeo 'FAIL' 'backend/dist' "$inst\app\dist\index.html is missing."; $ok = $false }
    if ($datos -and (Test-Path -LiteralPath (Join-Path $datos 'arranque-error.log'))) { Add-Chequeo 'WARN' 'backend/startup' "$datos\arranque-error.log exists (errors from some start)." }

    # detectores registrados / en linea
    $limite = (Get-Date).AddSeconds($(if ($SinEmpuje) { 0 } else { $EsperarSegundos }))
    $arriba = @()
    do {
        $dd = Invoke-Get "$base/api/detectors"
        $lista = @()
        if ($dd.Estado -eq 200) { try { $lista = @(($dd.Cuerpo | ConvertFrom-Json).detectors) } catch { $lista = @() } }
        $arriba = @($lista | Where-Object { $_.up -eq $true })
        if ($arriba.Count -gt 0 -or $SinEmpuje) { break }
        Start-Sleep -Seconds 3
    } while ((Get-Date) -lt $limite)
    $script:DetectoresArriba = $arriba
    if ($arriba.Count -gt 0) {
        Add-Chequeo 'OK' 'backend/detectors' ("Online: " + (($arriba | ForEach-Object { "$($_.name) (events: $($_.events_total))" }) -join ', ') + '.')
    }
    elseif ($script:RolActual -eq 'ambos' -or $script:ExigeDetector) {
        Add-Chequeo 'FAIL' 'backend/detectors' "No detector online after $EsperarSegundos s (registered: $(@($lista).Count))."; $ok = $false
    }
    else {
        Add-Chequeo 'WARN' 'backend/detectors' "No detector online yet (registered: $(@($lista).Count))."
    }
    return $ok
}

# ------------------------------------------------------------------------------------------ Detector
# Detector mode: logs (no sniffer, LOCAL SERVICE) or sniffer (SYSTEM + raw sockets). Reads the task, the process and /api/status.
function Test-ModoDetector {
    param([string]$Svc, [int]$Api, $Ini)
    $ok = $true
    $sniffer = ($Ini['general.sniffer'] -eq '1')
    $t = Get-EstadoTarea $Svc
    if ($t) {
        $uid = ([regex]::Match([string]$t.Xml, '<UserId>([^<]+)</UserId>')).Groups[1].Value
        if ($sniffer) {
            if ($uid -in 'S-1-5-18', 'SYSTEM') { Add-Chequeo 'OK' 'detector/account' 'Sniffer mode: the task runs as SYSTEM (needed for raw sockets).' }
            else { Add-Chequeo 'FAIL' 'detector/account' "Sniffer mode but the task runs as $uid (SYSTEM is required)."; $ok = $false }
        }
        else {
            if ($uid -in 'S-1-5-19', 'LOCAL SERVICE') { Add-Chequeo 'OK' 'detector/account' 'Log mode: the task runs as LOCAL SERVICE (no administrator privileges, no SYSTEM).' }
            else { Add-Chequeo 'FAIL' 'detector/account' "Log mode but the task runs as $uid (LOCAL SERVICE expected: it must not have more privileges than needed)."; $ok = $false }
        }
    }
    $datos = $Ini['general.ruta_datos']
    $tokenFile = if ($datos) { Join-Path $datos 'detector.token' } else { '' }
    if (-not $tokenFile -or -not (Test-Path -LiteralPath $tokenFile)) { Add-Chequeo 'WARN' 'detector/mode' "Could not read the token ($tokenFile): /api/status is not checked."; return $ok }
    $token = ([System.IO.File]::ReadAllText($tokenFile, [System.Text.Encoding]::UTF8)).Trim()
    $r = Invoke-Get "http://127.0.0.1:$Api/api/status" @{ Authorization = "Bearer $token" }
    if ($r.Estado -ne 200) { Add-Chequeo 'FAIL' 'detector/mode' "GET /api/status -> $($r.Estado) $($r.Error)"; return $false }
    $st = $r.Cuerpo | ConvertFrom-Json
    $sockets = @($st.sockets)
    if ($sniffer) {
        if ($st.sniffer -eq $true -and $sockets.Count -gt 0) { Add-Chequeo 'OK' 'detector/mode' "Sniffer mode: $($sockets.Count) capture interface(s) open." }
        else { Add-Chequeo 'FAIL' 'detector/mode' 'Sniffer mode but no capture interface is open (is SYSTEM/Administrator missing?).'; $ok = $false }
    }
    else {
        if ($st.sniffer -eq $false -and $sockets.Count -eq 0) { Add-Chequeo 'OK' 'detector/mode' "Log mode: capture.sniffer=false, 0 raw sockets open (mode '$($st.mode)')." }
        else { Add-Chequeo 'FAIL' 'detector/mode' "Log mode with no raw sockets was expected but /api/status says sniffer=$($st.sniffer), sockets=$($sockets.Count)."; $ok = $false }
        $pt = $st.perf_trace
        if (-not $pt -or $pt.enabled -ne $true) { Add-Chequeo 'FAIL' 'detector/perf-trace' 'perf-trace following is turned off: without the sniffer the detector would see no calls.'; $ok = $false }
        elseif ([int]$pt.files -eq 0) { Add-Chequeo 'FAIL' 'detector/perf-trace' "Following 0 perf-trace-*.log files: is the Web Client log path right and can the account read it? ($($Ini['general.ruta_logs_webclient']))"; $ok = $false }
        else { Add-Chequeo 'OK' 'detector/perf-trace' "Following $($pt.files) perf-trace files (events published: $($pt.events), unpaired: $($pt.unpaired))." }
        if ($pt -and $pt.last_error) { Add-Chequeo 'WARN' 'detector/perf-trace' "Last error: $($pt.last_error)" }
    }
    foreach ($w in @($st.warnings)) { if ($w) { Add-Chequeo 'WARN' 'detector/warning' ([string]$w) } }
    return $ok
}

function Test-Detector {
    param([string]$IniRuta)
    $i = Read-Ini $IniRuta
    $svc = $i['general.nombre_servicio']; $api = [int]$i['general.api_puerto']; $inst = $i['general.ruta_instalacion']
    Add-Chequeo 'OK' 'detector/answers' "$IniRuta (task $svc, local API $api, backend $($i['backend.host']):$($i['backend.puerto']))."
    $ok = Test-ServicioEnEjecucion $svc 'detector' $inst (Join-Path $inst 'app\B1Monitor.Detector.dll')
    if (-not (Test-FirmasInstalacion $inst 'detector')) { $ok = $false }
    $h = Invoke-Get "http://127.0.0.1:$api/api/health"
    if ($h.Estado -eq 200) { Add-Chequeo 'OK' 'detector/api' "GET /api/health (127.0.0.1:$api) -> 200." } else { Add-Chequeo 'FAIL' 'detector/api' "GET /api/health -> $($h.Estado) $($h.Error)"; $ok = $false }
    if (-not (Test-ModoDetector $svc $api $i)) { $ok = $false }
    $dll = Join-Path $inst 'app\B1Monitor.Detector.dll'
    $exe = Join-Path $inst 'runtime\dotnet.exe'
    if (-not (Test-Path -LiteralPath $dll) -or -not (Test-Path -LiteralPath $exe)) { Add-Chequeo 'FAIL' 'detector/assembly' "$dll or $exe is missing."; return $false }
    $limite = (Get-Date).AddSeconds($(if ($SinEmpuje) { 0 } else { $EsperarSegundos }))
    $pushOk = $false; $eventos = @()
    do {
        $r = Invoke-Exe $exe @($dll, 'status', '--respuestas', $IniRuta, '--json')
        $eventos = @($r.Salida -split "`r?`n" | Where-Object { $_.Trim().StartsWith('{') } | ForEach-Object { try { $_ | ConvertFrom-Json } catch { } } | Where-Object { $_ -and $_.PSObject.Properties.Name -contains 'paso' })
        $push = $eventos | Where-Object { $_.paso -eq 'push' } | Select-Object -First 1
        if ($push -and $push.estado -eq 'ok') { $pushOk = $true; break }
        if ($SinEmpuje) { break }
        Start-Sleep -Seconds 3
    } while ((Get-Date) -lt $limite)
    if ($pushOk) { Add-Chequeo 'OK' 'detector/push' $push.mensaje }
    elseif ($SinEmpuje) { Add-Chequeo 'WARN' 'detector/push' 'Not checked (-SinEmpuje).' }
    else { Add-Chequeo 'FAIL' 'detector/push' $(if ($push) { $push.mensaje } else { 'status did not report the push.' }); $ok = $false }
    $desc = $eventos | Where-Object { $_.paso -eq 'descartes' } | Select-Object -First 1
    if ($desc -and $desc.estado -ne 'ok') { Add-Chequeo 'WARN' 'detector/drops' $desc.mensaje }
    return $ok
}

# ------------------------------------------------------------------------------------------ main
$hayB = Test-Path -LiteralPath $RespuestasBackend
$hayD = Test-Path -LiteralPath $RespuestasDetector
$verB = ($Rol -in 'backend', 'ambos') -or ($Rol -eq 'auto' -and $hayB)
$verD = ($Rol -in 'detector', 'ambos') -or ($Rol -eq 'auto' -and $hayD)
if (-not $verB -and -not $verD) {
    Write-Host "[FAIL] nothing to verify: neither $RespuestasBackend nor $RespuestasDetector exists (pass -RespuestasBackend/-RespuestasDetector)." -ForegroundColor Red
    exit 2
}
if ($verB -and -not $hayB) { Write-Host "[FAIL] $RespuestasBackend does not exist" -ForegroundColor Red; exit 2 }
if ($verD -and -not $hayD) { Write-Host "[FAIL] $RespuestasDetector does not exist" -ForegroundColor Red; exit 2 }
$script:RolActual = $(if ($verB -and $verD) { 'ambos' } elseif ($verB) { 'backend' } else { 'detector' })
$script:ExigeDetector = $false
$script:DetectoresArriba = @()
try {
    # With both on the same machine the detector takes a few seconds to appear: the detector is verified first (it waits for its push)
    if ($verD) { [void](Test-Detector $RespuestasDetector) }
    if ($verB) { [void](Test-Backend $RespuestasBackend) }
}
catch {
    Add-Chequeo 'FAIL' 'verify' "Unexpected exception: $($_.Exception.Message)"
}
$fallos = @($script:Res | Where-Object { $_.nivel -eq 'FAIL' }).Count
$avisos = @($script:Res | Where-Object { $_.nivel -eq 'WARN' }).Count
Write-Host ''
Write-Host ("RESULT: {0} ({1} checks, {2} failures, {3} warnings)" -f $(if ($fallos -eq 0) { 'PASSED' } else { 'FAILED' }), $script:Res.Count, $fallos, $avisos) -ForegroundColor $(if ($fallos -eq 0) { 'Green' } else { 'Red' })
if ($Json) {
    (@{ ok = ($fallos -eq 0); fallos = $fallos; avisos = $avisos; comprobaciones = @($script:Res) } | ConvertTo-Json -Depth 4 -Compress)
}
exit $(if ($fallos -eq 0) { 0 } else { 1 })
