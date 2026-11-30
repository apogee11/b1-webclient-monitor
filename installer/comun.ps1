# comun.ps1 - biblioteca comun de los scripts de instalacion y desinstalacion. PowerShell 5.1.
# No se ejecuta sola: cada script la carga con   . (Join-Path $PSScriptRoot 'comun.ps1')
# Los scripts NO contienen logica de negocio: recogen valores, escriben respuestas.ini, invocan el exe .NET
# (subcomandos con --json) y pintan lo que devuelve. Toda regla de validacion vive en el exe.

# Clave de alta COMPARTIDA por defecto (UAT): fija, reutilizable y sin caducidad. La usan por igual el instalador del servidor
# central (que la registra) y el del detector (que la presenta); se cambia con -ClaveAlta en ambos. Formato XXXX-XXXX-XXXX
# (letras y numeros, sin I, L, O ni U). Quien la conozca y llegue al puerto del servidor central puede dar de alta un detector:
# es una comodidad de UAT, no un secreto fuerte (ver docs\operations.md, riesgos).
$script:ClaveAltaPorDefecto = 'SE1D-0RB1-M0N1'
# Copia PUBLICA del certificado del servidor central. En Program Files porque se importa como raiz de confianza: cualquiera la lee,
# solo administradores la escriben (en ProgramData un usuario podria crear antes las carpetas y cambiarla).
$script:CertificadoPublico = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'Seidor\B1WebClientMonitor\Certificate\central-server.cer'

$script:VentanaActiva = $false
$script:Instalando = $false

# ---------------------------------------------------------------- fichero de respuestas (.ini)

# Lee un .ini en una tabla ordenada seccion -> (clave -> valor). Ignora lineas vacias y comentarios (; #).
function Read-IniMonitor {
    param([Parameter(Mandatory)][string]$Ruta)
    $res = [ordered]@{}
    $seccion = $null
    foreach ($bruta in [System.IO.File]::ReadAllLines($Ruta, [System.Text.Encoding]::UTF8)) {
        $linea = $bruta.Trim().TrimStart([char]0xFEFF)
        if ($linea.Length -eq 0 -or $linea[0] -eq ';' -or $linea[0] -eq '#') { continue }
        if ($linea[0] -eq '[' -and $linea.EndsWith(']')) {
            $seccion = $linea.Substring(1, $linea.Length - 2).Trim().ToLowerInvariant()
            if (-not $res.Contains($seccion)) { $res[$seccion] = [ordered]@{} }
            continue
        }
        $i = $linea.IndexOf('=')
        if ($i -gt 0 -and $null -ne $seccion) {
            $res[$seccion][$linea.Substring(0, $i).Trim().ToLowerInvariant()] = $linea.Substring($i + 1).Trim()
        }
    }
    return $res
}

# Escribe un .ini (UTF-8 sin BOM) desde seccion -> (clave -> valor). Omite las claves vacias y las secciones sin claves.
function Write-IniMonitor {
    param([Parameter(Mandatory)][string]$Ruta, [Parameter(Mandatory)]$Secciones)
    $sb = New-Object System.Text.StringBuilder
    foreach ($seccion in $Secciones.Keys) {
        $claves = $Secciones[$seccion]
        $con = @($claves.Keys | Where-Object { "$($claves[$_])".Length -gt 0 })
        if ($con.Count -eq 0) { continue }
        if ($sb.Length -gt 0) { [void]$sb.Append("`r`n") }
        [void]$sb.Append("[$seccion]`r`n")
        foreach ($k in $con) { [void]$sb.Append("$k=$($claves[$k])`r`n") }
    }
    [System.IO.File]::WriteAllText($Ruta, $sb.ToString(), (New-Object System.Text.UTF8Encoding $false))
}

# Devuelve el valor de seccion.clave o '' si no existe.
function Get-IniValor {
    param($Ini, [string]$Seccion, [string]$Clave)
    if ($Ini.Contains($Seccion) -and $Ini[$Seccion].Contains($Clave)) { return [string]$Ini[$Seccion][$Clave] }
    return ''
}

# Carpeta temporal propia (en el %TEMP% del administrador). Para respuestas.ini, que puede llevar el codigo de alta.
function New-DirectorioTemporalMonitor {
    $d = Join-Path ([System.IO.Path]::GetTempPath()) ('seidor-monitor-' + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $d | Out-Null
    return $d
}

function Remove-DirectorioTemporalMonitor {
    param([string]$Ruta)
    if ($Ruta -and (Test-Path -LiteralPath $Ruta)) { Remove-Item -LiteralPath $Ruta -Recurse -Force -ErrorAction SilentlyContinue }
}

# ---------------------------------------------------------------- invocacion del exe (contrato --json)

function ConvertTo-ArgumentoProceso {
    param([string]$Texto)
    if ($Texto.Length -gt 0 -and $Texto -notmatch '[\s"]') { return $Texto }
    return '"' + ($Texto -replace '(\\*)"', '$1$1\"' -replace '(\\+)$', '$1$1') + '"'
}

# Ejecuta un subcomando del exe y devuelve @{ Codigo; Eventos; Errores; Milisegundos }.
# Cada linea de stdout es un objeto {"paso","estado","mensaje"} (estado: inicio|ok|aviso|error); una linea que no sea JSON
# se trata como un evento ok. -Entrada se escribe en la entrada estandar (secretos: nunca van en argumentos ni en ficheros).
# -AlEvento recibe cada evento nada mas llegar (para pintar el progreso en la ventana o la consola).
function Invoke-ExeMonitor {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$Exe,
        [Parameter(Mandatory)][string[]]$Argumentos,
        [string]$Entrada,
        [scriptblock]$AlEvento
    )
    # El producto no tiene .exe propio: -Exe es el ensamblado (B1Monitor.X.dll) y se ejecuta con el dotnet.exe firmado por Microsoft.
    if ($Exe.EndsWith('.dll', [System.StringComparison]::OrdinalIgnoreCase)) {
        $Argumentos = @($Exe) + $Argumentos
        $Exe = Get-LanzadorApp $Exe
    }
    $reloj = [System.Diagnostics.Stopwatch]::StartNew()
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $Exe
    $psi.Arguments = (($Argumentos | ForEach-Object { ConvertTo-ArgumentoProceso $_ }) -join ' ')
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.RedirectStandardInput = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.StandardOutputEncoding = [System.Text.Encoding]::UTF8
    $psi.StandardErrorEncoding = [System.Text.Encoding]::UTF8
    $p = [System.Diagnostics.Process]::Start($psi)
    try {
        # bytes UTF-8 directos: el StreamWriter de PowerShell 5.1 usa la pagina de la consola y estropea n con tilde, euro...
        if ($PSBoundParameters.ContainsKey('Entrada')) {
            $bytes = (New-Object System.Text.UTF8Encoding $false).GetBytes($Entrada + "`n")
            $p.StandardInput.BaseStream.Write($bytes, 0, $bytes.Length)
        }
        $p.StandardInput.BaseStream.Close()
        $errores = $p.StandardError.ReadToEndAsync()
        $eventos = New-Object System.Collections.ArrayList
        while ($true) {
            $lectura = $p.StandardOutput.ReadLineAsync()
            # con ventana, se sigue atendiendo al raton mientras el exe trabaja
            while ($script:VentanaActiva -and -not $lectura.IsCompleted) {
                [System.Windows.Forms.Application]::DoEvents()
                Start-Sleep -Milliseconds 15
            }
            $linea = $lectura.GetAwaiter().GetResult()
            if ($null -eq $linea) { break }
            $linea = $linea.TrimStart([char]0xFEFF)
            if ($linea.Trim().Length -eq 0) { continue }
            $ev = $null
            try { $ev = $linea | ConvertFrom-Json -ErrorAction Stop } catch { $ev = $null }
            if ($null -eq $ev -or -not ($ev.PSObject.Properties.Name -contains 'paso')) {
                $ev = [pscustomobject]@{ paso = 'salida'; estado = 'ok'; mensaje = $linea }
            }
            [void]$eventos.Add($ev)
            if ($AlEvento) { & $AlEvento $ev }
        }
        $p.WaitForExit()
        $textoErrores = $errores.GetAwaiter().GetResult().Trim()
        if ($textoErrores.Length -gt 0 -and $p.ExitCode -ne 0) {
            $ev = [pscustomobject]@{ paso = 'exe'; estado = 'error'; mensaje = $textoErrores }
            [void]$eventos.Add($ev)
            if ($AlEvento) { & $AlEvento $ev }
        }
        $reloj.Stop()
        return [pscustomobject]@{ Codigo = $p.ExitCode; Eventos = $eventos; Errores = $textoErrores; Milisegundos = $reloj.ElapsedMilliseconds }
    }
    finally {
        $p.Dispose()
    }
}

# Nombres en ingles de los pasos y campos que emite el exe (el contrato --json sigue usando los nombres internos).
$script:NombresPaso = @{
    alta = 'Registration'; ajustes = 'Settings'; api = 'Local API'; arranque = 'Startup'; backend = 'Central server'; cadena = 'Connection string'
    carpetas = 'Folders'; certificado = 'Certificate'; codigo = 'Registration key'; cola = 'Event queue'; conexion = 'Connection'; config = 'Config'
    datos = 'Data'; descartes = 'Dropped events'; detectores = 'Detectors'; salud = 'Health check'; servicio = 'Service'; perfil = 'Service profile'
    respuestas = 'Answers file'; token = 'Token'; push = 'Sending events'; init = 'Setup'; version = 'Version'; status = 'Status'
    copia = 'Copy files'; archivos = 'Remove files'; reinstalar = 'Reinstall'; instalacion = 'Install'; salida = 'Output'; exe = 'Process'
    logs_webclient = 'Web Client logs'; 'install-service' = 'Service install'; uninstall = 'Uninstall'
    ruta_datos = 'Data folder'; ruta_instalacion = 'Install folder'; ruta_logs = 'Log folder'; ruta_logs_webclient = 'Web Client logs folder'
    api_puerto = 'Local API port'; nombre = 'Detector name'; nombre_servicio = 'Service name'; rol = 'Role'; puerto = 'Port'; host = 'Address'
    huella = 'Certificate fingerprint'; host_publico = 'Server address'
    retencion_dias = 'History retention'; store_max_events = 'Queue size'
}
$script:NombresEstado = @{ inicio = 'start'; ok = 'ok'; aviso = 'warning'; error = 'error' }

# Texto de un evento para el registro: [estado] Nombre del paso: mensaje (todo en ingles).
function Format-EventoPaso {
    param($Evento)
    $p = [string]$Evento.paso
    $campo = $p.Substring($p.LastIndexOf('.') + 1)
    $nombre = if ($script:NombresPaso.ContainsKey($p)) { $script:NombresPaso[$p] }
        elseif ($p -like 'servicios.*') { "Service $campo" }
        elseif ($p -like 'nodos_sl.*') { "Service Layer node $campo" }
        elseif ($script:NombresPaso.ContainsKey($campo)) { $script:NombresPaso[$campo] }
        else { $p }
    $estado = if ($script:NombresEstado.ContainsKey([string]$Evento.estado)) { $script:NombresEstado[[string]$Evento.estado] } else { $Evento.estado }
    return ('[{0}] {1}: {2}' -f $estado, $nombre, $Evento.mensaje)
}

# Pinta un evento en la consola (modo sin ventana).
function Write-EventoPaso {
    param($Evento)
    $color = switch ($Evento.estado) { 'ok' { 'Green' } 'aviso' { 'Yellow' } 'error' { 'Red' } default { 'Gray' } }
    Write-Host (Format-EventoPaso $Evento) -ForegroundColor $color
}

# dotnet.exe con el que se ejecuta un ensamblado del producto: el runtime privado que lleva el paquete (<raiz>\runtime\dotnet.exe,
# con el ensamblado en <raiz>\app\). Solo si no existe (desarrollo, sin paquete) se usa el dotnet.exe del PATH.
function Get-LanzadorApp {
    param([Parameter(Mandatory)][string]$Dll)
    $raiz = Split-Path -Parent (Split-Path -Parent $Dll)
    $privado = Join-Path $raiz 'runtime\dotnet.exe'
    if (Test-Path -LiteralPath $privado) { return $privado }
    $global = Get-Command dotnet.exe -ErrorAction SilentlyContinue
    if ($global) { return $global.Source }
    throw "Runtime not found ($privado) and no dotnet.exe on PATH. The package is incomplete."
}

# ¿Existe la tarea programada del producto? (los "servicios" del producto son tareas del Programador de tareas.)
function Test-TareaProgramada {
    param([Parameter(Mandatory)][string]$Nombre)
    return ((Get-EstadoTarea $Nombre) -ne 'NoExiste')
}

# Estado de la tarea: 'NoExiste', 'Ejecutando' u 'Otro' (lista, deshabilitada...). Independiente del idioma de Windows.
function Get-EstadoTarea {
    param([Parameter(Mandatory)][string]$Nombre)
    try {
        $servicio = New-Object -ComObject 'Schedule.Service'
        $servicio.Connect()
        $t = $servicio.GetFolder('\').GetTask($Nombre)
        if ($t.State -eq 4) { return 'Ejecutando' }
        return 'Otro'
    }
    catch { return 'NoExiste' }
}

# Carpeta de instalacion de la tarea ya registrada (su accion es <carpeta>\runtime\dotnet.exe), o $null.
function Get-CarpetaInstalada {
    param([Parameter(Mandatory)][string]$Nombre)
    try {
        $servicio = New-Object -ComObject 'Schedule.Service'
        $servicio.Connect()
        $exe = $servicio.GetFolder('\').GetTask($Nombre).Definition.Actions.Item(1).Path.Trim('"')
        return (Split-Path -Parent (Split-Path -Parent $exe))
    }
    catch { return $null }
}

# Con -Reinstalar: se valida ANTES de quitar la instalacion actual. Solo se ignoran "ya esta instalado" y "puerto del servidor
# ocupado" (lo usa ella); un puerto mal escrito si cuenta.
function Test-AntesDeReinstalar {
    param([string]$Exe, [string]$Ini)
    $res = Invoke-ExeMonitor -Exe $Exe -Argumentos @('validar', '--respuestas', $Ini, '--json')
    $errores = @($res.Eventos | Where-Object { $_.estado -eq 'error' -and $_.paso -ne 'instalacion' -and -not ($_.paso -eq 'servidor.puerto' -and $_.mensaje -match 'already in use') })
    foreach ($e in $errores) { Write-EventoPaso $e }
    if ($errores.Count -gt 0) { Write-EventoPaso ([pscustomobject]@{ paso = 'reinstalar'; estado = 'error'; mensaje = 'Nothing was changed.' }) }
    return ($errores.Count -eq 0)
}

# Borra la carpeta solo si esta vacia (Remove-Item sin -Recurse sobre una con contenido pide confirmacion y se queda colgado).
function Remove-CarpetaVacia {
    param([string]$Ruta)
    if (-not $Ruta -or -not (Test-Path -LiteralPath $Ruta)) { return }
    if (Get-ChildItem -LiteralPath $Ruta -Force | Select-Object -First 1) { return }
    Remove-Item -LiteralPath $Ruta -Force -ErrorAction SilentlyContinue
}

# Quita, si estan VACIAS, las carpetas "B1WebClientMonitor" y "Seidor" que quedan por encima de una ruta del producto (la
# desinstalacion no deja carpetas huerfanas). Nunca borra nada que tenga contenido.
function Remove-PadresVaciosSeidor {
    param([string]$Ruta)
    if (-not $Ruta) { return }
    $dir = Split-Path -Parent $Ruta
    while ($dir -and ((Split-Path -Leaf $dir) -in @('B1WebClientMonitor', 'Seidor'))) {
        if (-not (Test-Path -LiteralPath $dir)) { $dir = Split-Path -Parent $dir; continue }
        if (Get-ChildItem -LiteralPath $dir -Force | Select-Object -First 1) { break }
        Remove-Item -LiteralPath $dir -Force -ErrorAction SilentlyContinue
        $dir = Split-Path -Parent $dir
    }
}

# Copia el ensamblado a una carpeta temporal. Con un .dll no se copia nada: el ensamblado y el runtime solo se LEEN al validar
# (no hay ningun .exe propio que bloquear), asi que se usa donde esta.
function Copy-ExeATemporal {
    param([Parameter(Mandatory)][string]$Exe, [Parameter(Mandatory)][string]$Temporal)
    if ($Exe.EndsWith('.dll', [System.StringComparison]::OrdinalIgnoreCase)) { return $Exe }
    $destino = Join-Path $Temporal (Split-Path $Exe -Leaf)
    Copy-Item -LiteralPath $Exe -Destination $destino -Force
    return $destino
}

# Copia ficheros y carpetas del paquete a la carpeta de instalacion (solo copia: no decide nada).
function Copy-ElementosPaquete {
    param([Parameter(Mandatory)][string]$Origen, [Parameter(Mandatory)][string]$Destino, [Parameter(Mandatory)][string[]]$Elementos)
    foreach ($e in $Elementos) {
        $src = Join-Path $Origen $e
        if (Test-Path -LiteralPath $src) { Copy-Item -LiteralPath $src -Destination $Destino -Recurse -Force }
    }
}

# "nombre:puerto" (lo que copia el instalador del servidor central), tambien "https://nombre:puerto/" o solo el nombre (8899).
function ConvertFrom-DireccionBackend {
    param([string]$Texto)
    $t = ([string]$Texto).Trim() -replace '^https?://', '' -replace '/.*$', ''
    $nombre = $t; $puerto = '8899'
    if ($t -match '^\[(.+)\](?::(.*))?$') { $nombre = $Matches[1]; if ($null -ne $Matches[2]) { $puerto = $Matches[2] } }
    elseif ($t -match '^([^:]*):([^:]*)$') { $nombre = $Matches[1]; $puerto = $Matches[2] }
    return [pscustomobject]@{ Host = $nombre; Puerto = $puerto }
}

# ---------------------------------------------------------------- validacion en vivo

# ---------------------------------------------------------------- tema y ventana base (WinForms)

function Get-TemaMonitor {
    param([string]$CarpetaMarca)
    Add-Type -AssemblyName System.Drawing
    $t = @{
        fondo = '#FFFFFF'; texto = '#1F2933'; acento = '#0A3D62'; acentoTexto = '#FFFFFF'; borde = '#C5CCD3'
        error = '#C00000'; aviso = '#B36B00'; correcto = '#007A00'
        fuenteNormal = 'Segoe UI'; fuenteTitulo = 'Segoe UI'; fuenteMono = 'Consolas'; tamano = 9
    }
    $ruta = Join-Path $CarpetaMarca 'tema.json'
    if (Test-Path -LiteralPath $ruta) {
        try {
            $j = [System.IO.File]::ReadAllText($ruta, [System.Text.Encoding]::UTF8) | ConvertFrom-Json
            foreach ($k in 'fondo', 'texto', 'acento', 'acentoTexto', 'borde', 'error', 'aviso', 'correcto') {
                if ($j.colores.$k) { $t[$k] = [string]$j.colores.$k }
            }
            if ($j.fuentes.normal) { $t.fuenteNormal = [string]$j.fuentes.normal }
            if ($j.fuentes.titulo) { $t.fuenteTitulo = [string]$j.fuentes.titulo }
            if ($j.fuentes.mono) { $t.fuenteMono = [string]$j.fuentes.mono }
            if ($j.fuentes.tamano) { $t.tamano = [double]$j.fuentes.tamano }
        }
        catch { Write-Warning "Could not read branding\tema.json. Using default colors." }
    }
    $conv = { param($h) [System.Drawing.ColorTranslator]::FromHtml($h) }
    return [pscustomobject]@{
        Fondo = (& $conv $t.fondo); Texto = (& $conv $t.texto); Acento = (& $conv $t.acento); AcentoTexto = (& $conv $t.acentoTexto)
        Borde = (& $conv $t.borde); Error = (& $conv $t.error); Aviso = (& $conv $t.aviso); Correcto = (& $conv $t.correcto)
        FuenteNormal = (New-Object System.Drawing.Font $t.fuenteNormal, ([single]$t.tamano))
        FuenteTitulo = (New-Object System.Drawing.Font $t.fuenteTitulo, ([single]($t.tamano + 4)), ([System.Drawing.FontStyle]::Bold))
        FuenteMono = (New-Object System.Drawing.Font $t.fuenteMono, ([single]$t.tamano))
    }
}

# Estilo de boton plano con respuesta al raton (iluminado al pasar, mas oscuro al pulsar). -Principal usa el color de acento.
function Set-EstiloBoton {
    param([System.Windows.Forms.Button]$Boton, $Tema, [switch]$Principal)
    $Boton.FlatStyle = 'Flat'
    $Boton.Cursor = [System.Windows.Forms.Cursors]::Hand
    $Boton.UseVisualStyleBackColor = $false
    if ($Principal) {
        $fondo = $Tema.Acento; $letra = $Tema.AcentoTexto
        $Boton.FlatAppearance.BorderColor = $Tema.Acento
        $Boton.FlatAppearance.MouseOverBackColor = [System.Windows.Forms.ControlPaint]::Light($Tema.Acento, 0.5)
        $Boton.FlatAppearance.MouseDownBackColor = [System.Windows.Forms.ControlPaint]::Dark($Tema.Acento, 0.1)
    }
    else {
        $fondo = $Tema.Fondo; $letra = $Tema.Texto
        $Boton.FlatAppearance.BorderColor = $Tema.Borde
        $Boton.FlatAppearance.MouseOverBackColor = [System.Drawing.ColorTranslator]::FromHtml('#DCEBF7')
        $Boton.FlatAppearance.MouseDownBackColor = [System.Drawing.ColorTranslator]::FromHtml('#C3DCF0')
    }
    $Boton.BackColor = $fondo
    $Boton.ForeColor = $letra
    # Un boton plano deshabilitado conserva su color: se pinta gris para que se vea que no se puede pulsar.
    $Boton.Add_EnabledChanged({
        if ($this.Enabled) { $this.BackColor = $fondo; $this.ForeColor = $letra }
        else { $this.BackColor = [System.Drawing.ColorTranslator]::FromHtml('#E4E7EB') }
    }.GetNewClosure())
    if (-not $Boton.Enabled) { $Boton.BackColor = [System.Drawing.ColorTranslator]::FromHtml('#E4E7EB') }
}

function New-Boton {
    param([string]$Texto, [string]$Nombre, $Tema, [switch]$Principal)
    $b = New-Object System.Windows.Forms.Button
    $b.Text = $Texto; $b.Name = $Nombre
    $b.Size = New-Object System.Drawing.Size 140, 34
    Set-EstiloBoton $b $Tema -Principal:$Principal
    return $b
}

# Crea la ventana: cabecera (nombre del producto y subtitulo), zona de contenido, barra de botones y registro.
# Devuelve @{ Form; Tema; Subtitulo; Contenido; Registro; BotonAtras; BotonPrincipal; BotonCerrar; Aviso }.
# Mientras $script:Instalando es $true la ventana no se puede cerrar.
function New-VentanaMonitor {
    param(
        [Parameter(Mandatory)][string]$Titulo,
        [Parameter(Mandatory)][string]$Producto,
        [Parameter(Mandatory)][string]$CarpetaMarca,
        [Parameter(Mandatory)][string]$TextoBoton,
        [string]$Subtitulo,
        [int]$Ancho = 820,
        [int]$Alto = 640
    )
    Add-Type -AssemblyName System.Windows.Forms
    Add-Type -AssemblyName System.Drawing
    [System.Windows.Forms.Application]::EnableVisualStyles()
    $tema = Get-TemaMonitor $CarpetaMarca

    $form = New-Object System.Windows.Forms.Form
    $form.Text = $Titulo
    $form.StartPosition = 'CenterScreen'
    $form.ClientSize = New-Object System.Drawing.Size $Ancho, $Alto
    $form.MinimumSize = New-Object System.Drawing.Size 640, 500
    $form.BackColor = $tema.Fondo
    $form.ForeColor = $tema.Texto
    $form.Font = $tema.FuenteNormal
    $form.Add_FormClosing({ param($s, $e) if ($script:Instalando) { $e.Cancel = $true } })

    $cabecera = New-Object System.Windows.Forms.Panel
    $cabecera.Dock = 'Top'
    $cabecera.Height = 72
    $cabecera.BackColor = $tema.Acento
    $sub = New-Object System.Windows.Forms.Label
    $sub.Name = 'subtitulo'; $sub.Text = $Subtitulo; $sub.ForeColor = $tema.AcentoTexto
    $sub.Dock = 'Fill'; $sub.TextAlign = 'TopLeft'
    $sub.Padding = New-Object System.Windows.Forms.Padding 16, 4, 0, 0
    $nombre = New-Object System.Windows.Forms.Label
    $nombre.Text = $Producto
    $nombre.Font = $tema.FuenteTitulo
    $nombre.ForeColor = $tema.AcentoTexto
    $nombre.Dock = 'Top'; $nombre.Height = 42
    $nombre.TextAlign = 'BottomLeft'
    $nombre.Padding = New-Object System.Windows.Forms.Padding 16, 0, 0, 0
    $cabecera.Controls.Add($sub)
    $cabecera.Controls.Add($nombre)

    $registro = New-Object System.Windows.Forms.TextBox
    $registro.Multiline = $true
    $registro.ReadOnly = $true
    $registro.ScrollBars = 'Vertical'
    $registro.Dock = 'Bottom'
    $registro.Height = 140
    $registro.Font = $tema.FuenteMono
    $registro.BackColor = [System.Drawing.Color]::White
    $registro.Name = 'registro'

    $botones = New-Object System.Windows.Forms.Panel
    $botones.Dock = 'Bottom'
    $botones.Height = 58
    $botones.BackColor = [System.Drawing.ColorTranslator]::FromHtml('#F4F6F8')
    $fila = New-Object System.Windows.Forms.FlowLayoutPanel
    $fila.Dock = 'Right'; $fila.AutoSize = $true; $fila.WrapContents = $false
    $fila.Padding = New-Object System.Windows.Forms.Padding 0, 9, 9, 0
    $atras = New-Boton '< Back' 'botonAtras' $tema
    $atras.Visible = $false
    $principal = New-Boton $TextoBoton 'botonPrincipal' $tema -Principal
    $principal.Enabled = $false
    $cerrar = New-Boton 'Close' 'botonCerrar' $tema
    $cerrar.Add_Click({ $this.FindForm().Close() })
    $fila.Controls.AddRange(@($atras, $principal, $cerrar))
    $aviso = New-Object System.Windows.Forms.Label
    $aviso.Name = 'avisoGeneral'
    $aviso.Dock = 'Fill'
    $aviso.TextAlign = 'MiddleLeft'
    $aviso.Padding = New-Object System.Windows.Forms.Padding 16, 0, 8, 0
    $botones.Controls.Add($aviso)
    $botones.Controls.Add($fila)

    $contenido = New-Object System.Windows.Forms.Panel
    $contenido.Dock = 'Fill'
    $contenido.AutoScroll = $true
    $contenido.Padding = New-Object System.Windows.Forms.Padding 16, 12, 16, 12

    $form.Controls.Add($contenido)
    $form.Controls.Add($registro)
    $form.Controls.Add($botones)
    $form.Controls.Add($cabecera)
    $contenido.BringToFront()

    return [pscustomobject]@{
        Form = $form; Tema = $tema; Subtitulo = $sub; Contenido = $contenido; Registro = $registro
        BotonAtras = $atras; BotonPrincipal = $principal; BotonCerrar = $cerrar; Aviso = $aviso
    }
}

# ---------------------------------------------------------------- asistente por pasos
# Pasos de datos (los pone cada instalador) -> Installing (progreso y registro) -> Result (correcto o error) -> pasos finales
# (opcionales, solo si la instalacion fue bien).

# Panel de un paso. -AltoMinimo hace aparecer la barra de desplazamiento si la ventana es mas baja.
function New-PaginaAsistente {
    param($Ventana, [int]$AltoMinimo = 0)
    $p = New-Object System.Windows.Forms.Panel
    $p.Dock = 'Fill'; $p.AutoScroll = $true; $p.Visible = $false
    if ($AltoMinimo -gt 0) { $p.AutoScrollMinSize = New-Object System.Drawing.Size 0, $AltoMinimo }
    $Ventana.Contenido.Controls.Add($p)
    return $p
}

# Monta el asistente. -Pasos: @{ Nombre; Panel; Boton (texto del boton principal) } en orden. Anade las paginas de progreso y
# resultado y deja el estado en $script:Asistente. -PasosFinales: mismos campos, van despues del resultado correcto.
function Initialize-Asistente {
    param($Ventana, [object[]]$Pasos, [object[]]$PasosFinales = @())
    $tema = $Ventana.Tema

    $progreso = New-PaginaAsistente $Ventana
    $actual = New-Object System.Windows.Forms.Label
    $actual.Name = 'pasoActual'; $actual.Dock = 'Top'; $actual.Height = 44; $actual.TextAlign = 'MiddleLeft'
    $barra = New-Object System.Windows.Forms.ProgressBar
    $barra.Dock = 'Top'; $barra.Height = 14; $barra.MarqueeAnimationSpeed = 25
    $hueco = New-Object System.Windows.Forms.Panel
    $hueco.Dock = 'Top'; $hueco.Height = 12
    $Ventana.Registro.Dock = 'Fill'
    $progreso.Controls.Add($Ventana.Registro)
    $progreso.Controls.Add($hueco)
    $progreso.Controls.Add($barra)
    $progreso.Controls.Add($actual)

    $resultado = New-PaginaAsistente $Ventana
    $icono = New-Object System.Windows.Forms.Label
    $icono.Name = 'icono'; $icono.Dock = 'Top'; $icono.Height = 78; $icono.TextAlign = 'MiddleLeft'
    $icono.Font = New-Object System.Drawing.Font 'Segoe UI Symbol', 36
    $titulo = New-Object System.Windows.Forms.Label
    $titulo.Name = 'tituloResultado'; $titulo.Dock = 'Top'; $titulo.Height = 36
    $titulo.Font = $tema.FuenteTitulo
    $detalle = New-Object System.Windows.Forms.Label
    $detalle.Name = 'detalleResultado'; $detalle.Dock = 'Top'; $detalle.AutoSize = $true
    $detalle.MaximumSize = New-Object System.Drawing.Size 760, 0
    $detalle.Padding = New-Object System.Windows.Forms.Padding 0, 4, 0, 14
    $copiar = New-Object System.Windows.Forms.TableLayoutPanel
    $copiar.Name = 'panelCopiar'; $copiar.Dock = 'Top'; $copiar.AutoSize = $true; $copiar.Visible = $false; $copiar.ColumnCount = 2
    [void]$copiar.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle ([System.Windows.Forms.SizeType]::Percent), 100))
    [void]$copiar.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle ([System.Windows.Forms.SizeType]::AutoSize)))
    $caja = New-Object System.Windows.Forms.TextBox
    $caja.Name = 'textoCopiar'; $caja.ReadOnly = $true; $caja.Anchor = 'Left,Right'
    $caja.Font = New-Object System.Drawing.Font $tema.FuenteMono.FontFamily, 14
    $btnCopiar = New-Boton 'Copy' 'botonCopiar' $tema
    $btnCopiar.Add_Click({
        [System.Windows.Forms.Clipboard]::SetText($caja.Text)
        $this.Text = "Copied $([char]0x2714)"
    }.GetNewClosure())
    $copiar.Controls.Add($caja, 0, 0)
    $copiar.Controls.Add($btnCopiar, 1, 0)
    $resultado.Controls.Add($copiar)
    $resultado.Controls.Add($detalle)
    $resultado.Controls.Add($titulo)
    $resultado.Controls.Add($icono)
    # El texto largo se ajusta al ancho de la ventana.
    $resultado.Add_SizeChanged({ $detalle.MaximumSize = New-Object System.Drawing.Size ([Math]::Max(200, $this.ClientSize.Width - 8)), 0 }.GetNewClosure())

    $todos = @($Pasos) + @(
        @{ Nombre = 'Installing'; Panel = $progreso; Boton = 'Next >' }
        @{ Nombre = 'Result'; Panel = $resultado; Boton = '' }
    ) + @($PasosFinales)
    $script:Asistente = [pscustomobject]@{
        Ventana = $Ventana; Pasos = $todos; Indice = 0; Datos = @($Pasos).Count; Correcto = $false
        Actual = $actual; Barra = $barra; Icono = $icono; Titulo = $titulo; Detalle = $detalle; Copiar = $copiar; Caja = $caja
        BotonCopiar = $btnCopiar; Errores = (New-Object System.Collections.ArrayList)
    }
}

# Muestra el paso $Indice (desde 0). El boton principal queda deshabilitado en los pasos de datos hasta que se validen.
function Show-PasoAsistente {
    param([int]$Indice)
    $a = $script:Asistente; $v = $a.Ventana
    $a.Indice = $Indice
    for ($i = 0; $i -lt $a.Pasos.Count; $i++) { $a.Pasos[$i].Panel.Visible = ($i -eq $Indice) }
    $v.Subtitulo.Text = "Step $($Indice + 1) of $($a.Pasos.Count): $($a.Pasos[$Indice].Nombre)"
    $esResultado = ($Indice -eq $a.Datos + 1)
    $esFinal = ($Indice -gt $a.Datos + 1)
    $sigue = ($esResultado -and $a.Correcto -and $a.Pasos.Count -gt $a.Datos + 2)
    $v.BotonPrincipal.Text = $(if ($sigue) { 'Next >' } else { $a.Pasos[$Indice].Boton })
    $v.BotonPrincipal.Visible = (-not $esResultado) -or $sigue
    $v.BotonPrincipal.Enabled = $sigue -or $esFinal
    $v.BotonAtras.Visible = (($Indice -gt 0 -and $Indice -lt $a.Datos) -or ($esResultado -and -not $a.Correcto))
    $v.BotonCerrar.Text = $(if ($esFinal) { 'Finish' } elseif ($esResultado) { 'Close' } else { 'Cancel' })
    $v.BotonCerrar.Enabled = $true
    $v.Aviso.Text = ''
}

# Pasa a "Installing", ejecuta $Accion (recibe el bloque que pinta cada evento; devuelve @{ Correcto; Titulo; Detalle; Copiar })
# y prepara la pagina de resultado. "Next >" se habilita al terminar.
function Invoke-InstalacionAsistente {
    param([scriptblock]$Accion)
    $a = $script:Asistente; $v = $a.Ventana
    Show-PasoAsistente $a.Datos
    $a.Errores.Clear(); $v.Registro.Clear()
    $a.Actual.Text = 'Starting...'
    $a.Barra.Style = 'Marquee'
    $v.BotonCerrar.Enabled = $false
    $script:Instalando = $true
    $pinta = {
        param($e)
        if ($e.estado -eq 'error') { [void]$script:Asistente.Errores.Add([string]$e.mensaje) }
        $script:Asistente.Actual.Text = [string]$e.mensaje
        Add-EventoRegistro $script:Asistente.Ventana $e
    }
    try { $r = & $Accion $pinta }
    catch {
        & $pinta ([pscustomobject]@{ paso = 'instalacion'; estado = 'error'; mensaje = $_.Exception.Message })
        $r = @{ Correcto = $false; Titulo = 'Installation failed'; Detalle = '' }
    }
    finally { $script:Instalando = $false }

    $a.Correcto = [bool]$r.Correcto
    $a.Barra.Style = 'Continuous'; $a.Barra.Value = $(if ($a.Correcto) { 100 } else { 0 })
    $a.Actual.Text = $(if ($a.Correcto) { 'Finished. Press Next.' } else { 'Finished with errors. Press Next.' })
    $a.Icono.Text = [string][char]$(if ($a.Correcto) { 0x2714 } else { 0x2718 })
    $a.Icono.ForeColor = Get-ColorNivel $v.Tema $(if ($a.Correcto) { 'ok' } else { 'error' })
    $a.Titulo.Text = $r.Titulo
    $texto = [string]$r.Detalle
    if (-not $a.Correcto -and $a.Errores.Count -gt 0) { $texto = ($a.Errores -join "`r`n") + $(if ($texto) { "`r`n`r`n$texto" } else { '' }) }
    $a.Detalle.Text = $texto
    $a.Copiar.Visible = [bool]$r.Copiar
    $a.Caja.Text = [string]$r.Copiar
    $v.BotonPrincipal.Enabled = $true
}

# Anade una linea al registro de la ventana.
function Add-RegistroVentana {
    param($Ventana, [string]$Texto)
    $Ventana.Registro.AppendText($Texto + "`r`n")
    [System.Windows.Forms.Application]::DoEvents()
}

function Add-EventoRegistro {
    param($Ventana, $Evento)
    Add-RegistroVentana $Ventana (Format-EventoPaso $Evento)
}

# Color de un nivel (ok|aviso|error) segun el tema.
function Get-ColorNivel {
    param($Tema, [string]$Nivel)
    switch ($Nivel) { 'error' { return $Tema.Error } 'aviso' { return $Tema.Aviso } default { return $Tema.Correcto } }
}

# Aplica los eventos de un validar a las etiquetas de estado de los campos (clave = campo del exe, p. ej. 'servidor.puerto').
# Devuelve @{ Errores; Avisos; Sueltos } donde Sueltos son los eventos sin campo asociado (instalacion...).
function Update-EstadosValidacion {
    param($Eventos, [hashtable]$Etiquetas, $Tema)
    foreach ($k in $Etiquetas.Keys) { $Etiquetas[$k].Text = ''; $Etiquetas[$k].Tag = $null }
    $errores = 0; $avisos = 0
    $sueltos = New-Object System.Collections.ArrayList
    foreach ($ev in $Eventos) {
        if ($ev.estado -eq 'error') { $errores++ } elseif ($ev.estado -eq 'aviso') { $avisos++ }
        if ($Etiquetas.ContainsKey($ev.paso)) {
            $et = $Etiquetas[$ev.paso]
            if ($ev.estado -eq 'error' -or $ev.estado -eq 'aviso' -or -not $et.Text) {
                $et.Text = $ev.mensaje
                $et.ForeColor = Get-ColorNivel $Tema $ev.estado
                $et.Tag = $ev.estado
            }
        }
        else { [void]$sueltos.Add($ev) }
    }
    return [pscustomobject]@{ Errores = $errores; Avisos = $avisos; Sueltos = $sueltos }
}

# Aplica una funcion de validacion con un pequeno retardo (varias teclas seguidas = una sola llamada al exe).
function New-TemporizadorValidacion {
    param([scriptblock]$Accion, [int]$Retardo = 350)
    $t = New-Object System.Windows.Forms.Timer
    $t.Interval = $Retardo
    $t.Add_Tick({ $this.Stop(); & $this.Tag }.GetNewClosure())
    $t.Tag = $Accion
    return $t
}

# Enlaza un campo con la validacion: mientras se escribe (con retardo) y al salir del campo.
function Register-ValidacionCampo {
    param([System.Windows.Forms.Control]$Control, $Temporizador)
    $Control.Add_TextChanged({ $Temporizador.Stop(); $Temporizador.Start() }.GetNewClosure())
    $Control.Add_Leave({ $Temporizador.Stop(); $Temporizador.Start() }.GetNewClosure())
}

# Fila de formulario (rotulo | control) y, debajo del control, su mensaje de validacion. Devuelve la etiqueta del mensaje.
function Add-FilaFormulario {
    param(
        [Parameter(Mandatory)][System.Windows.Forms.TableLayoutPanel]$Tabla,
        [Parameter(Mandatory)][AllowEmptyString()][string]$Rotulo,
        [Parameter(Mandatory)][System.Windows.Forms.Control]$Control,
        $Tema,
        [string]$Ayuda
    )
    foreach ($i in 1, 2) { [void]$Tabla.RowStyles.Add((New-Object System.Windows.Forms.RowStyle ([System.Windows.Forms.SizeType]::AutoSize))) }
    $fila = $Tabla.RowCount
    $Tabla.RowCount += 2
    $et = New-Object System.Windows.Forms.Label
    $et.Text = $Rotulo
    $et.AutoSize = $true
    $et.Anchor = 'Left'
    $et.Margin = New-Object System.Windows.Forms.Padding 0, 4, 8, 4
    $estado = New-Object System.Windows.Forms.Label
    $estado.AutoSize = $true
    $estado.Anchor = 'Left,Right'
    $estado.Margin = New-Object System.Windows.Forms.Padding 0, 0, 0, 4
    $Control.Margin = New-Object System.Windows.Forms.Padding 0, 3, 0, 1
    if ($Control -is [System.Windows.Forms.TextBox] -or $Control -is [System.Windows.Forms.ComboBox] -or $Control -is [System.Windows.Forms.Panel]) { $Control.Anchor = 'Left,Right' }
    $Tabla.Controls.Add($et, 0, $fila)
    $Tabla.Controls.Add($Control, 1, $fila)
    $Tabla.Controls.Add($estado, 1, $fila + 1)
    if ($Ayuda) {
        $tip = $Tabla.Tag
        if ($tip -is [System.Windows.Forms.ToolTip]) { $tip.SetToolTip($Control, $Ayuda) }
    }
    return $estado
}

# Tabla de dos columnas lista para Add-FilaFormulario.
function New-TablaFormulario {
    $t = New-Object System.Windows.Forms.TableLayoutPanel
    $t.Dock = 'Top'
    $t.AutoSize = $true
    $t.AutoSizeMode = 'GrowAndShrink'
    $t.ColumnCount = 2
    $t.RowCount = 0
    [void]$t.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle ([System.Windows.Forms.SizeType]::Absolute), 190))
    [void]$t.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle ([System.Windows.Forms.SizeType]::Percent), 100))
    $t.Tag = New-Object System.Windows.Forms.ToolTip
    return $t
}

# Guarda una captura de la ventana (sin mostrarla) en un PNG. Sirve para las pruebas automaticas de la ventana.
function Save-CapturaVentana {
    param($Ventana, [string]$Ruta)
    $f = $Ventana.Form
    $f.Opacity = 0
    $f.ShowInTaskbar = $false
    $f.Show()
    [System.Windows.Forms.Application]::DoEvents()
    $bmp = New-Object System.Drawing.Bitmap $f.Width, $f.Height
    try {
        $f.DrawToBitmap($bmp, (New-Object System.Drawing.Rectangle 0, 0, $f.Width, $f.Height))
        $bmp.Save($Ruta, [System.Drawing.Imaging.ImageFormat]::Png)
    }
    finally { $bmp.Dispose(); $f.Hide() }
}

# Campo de ruta: caja de texto con un boton «...» que abre el selector de carpeta (o de fichero con -Filtro). Devuelve la caja.
# El panel que contiene ambos va en la propiedad Tag de la caja (para anadirlo a una fila del formulario).
function New-CampoRuta {
    param([string]$Valor, [string]$Filtro, [string]$Descripcion = 'Choose a folder')
    $panel = New-Object System.Windows.Forms.Panel
    $panel.Height = 26
    $panel.Anchor = 'Left,Right'
    $panel.Width = 420
    $caja = New-Object System.Windows.Forms.TextBox
    $caja.Text = $Valor
    $caja.Dock = 'Fill'
    $boton = New-Object System.Windows.Forms.Button
    $boton.Text = '...'
    $boton.Dock = 'Right'
    $boton.Width = 34
    $boton.FlatStyle = 'Flat'
    $boton.Cursor = [System.Windows.Forms.Cursors]::Hand
    $boton.FlatAppearance.BorderColor = [System.Drawing.Color]::Silver
    $boton.FlatAppearance.MouseOverBackColor = [System.Drawing.ColorTranslator]::FromHtml('#DCEBF7')
    $boton.Add_Click({
        if ($Filtro) {
            $d = New-Object System.Windows.Forms.OpenFileDialog
            $d.Filter = $Filtro
            if ($d.ShowDialog() -eq 'OK') { $caja.Text = $d.FileName }
        }
        else {
            $d = New-Object System.Windows.Forms.FolderBrowserDialog
            $d.Description = $Descripcion
            if ($d.ShowDialog() -eq 'OK') { $caja.Text = $d.SelectedPath }
        }
    }.GetNewClosure())
    $panel.Controls.Add($caja)
    $panel.Controls.Add($boton)
    $caja.Tag = $panel
    return $caja
}

# Texto en claro de una SecureString (solo para pasarlo por la entrada estandar del exe; nunca se escribe en disco ni en el registro).
function ConvertTo-TextoPlano {
    param([System.Security.SecureString]$Segura)
    if ($null -eq $Segura) { return $null }
    $ptr = [System.Runtime.InteropServices.Marshal]::SecureStringToBSTR($Segura)
    try { return [System.Runtime.InteropServices.Marshal]::PtrToStringBSTR($ptr) }
    finally { [System.Runtime.InteropServices.Marshal]::ZeroFreeBSTR($ptr) }
}

# ---------------------------------------------------------------- ejecucion desde un clon del repositorio

# Si el script se lanzo desde un clon (sin app\ al lado, pero con release\ en la raiz), monta un paquete con lo ya compilado de
# release\ (source\build\build-release.ps1) en artifacts\paquete-<rol> y vuelve a lanzar desde ahi el mismo script con los
# mismos parametros. No compila nada: los servidores no necesitan SDK ni Node.
# Devuelve $null si no es un clon; si lo es, el codigo de salida.
function Invoke-DesdeClon {
    param([Parameter(Mandatory)][string]$Rol, [Parameter(Mandatory)][string]$Script, [Parameter(Mandatory)][string[]]$Scripts, [hashtable]$Parametros = @{})
    $raiz = Split-Path -Parent $PSScriptRoot
    if ((Test-Path -LiteralPath (Join-Path $PSScriptRoot 'app')) -or -not (Test-Path -LiteralPath (Join-Path $raiz 'release'))) { return $null }
    $release = Join-Path $raiz 'release'
    $app = Join-Path $release "$Rol\app"
    $dll = $(if ($Rol -eq 'backend') { 'B1Monitor.Backend.dll' } else { 'B1Monitor.Detector.dll' })
    if (-not (Test-Path -LiteralPath (Join-Path $app $dll)) -or -not (Test-Path -LiteralPath (Join-Path $release 'runtime\dotnet.exe'))) {
        Write-Error "The prebuilt files are missing: $release. Get a complete copy of the repository (git clone or pull). If they are still missing, ask the maintainers to run source\build\build-release.ps1 and commit the release folder."
        return 2
    }
    $paquete = Join-Path $raiz "artifacts\paquete-$Rol"
    foreach ($par in @(@($app, 'app'), @((Join-Path $release 'runtime'), 'runtime'), @((Join-Path $PSScriptRoot 'assets'), 'branding'))) {
        & robocopy $par[0] (Join-Path $paquete $par[1]) /MIR /NFL /NDL /NJH /NJS /NP /R:5 /W:2 | Out-Null
        if ($LASTEXITCODE -ge 8) { Write-Error "robocopy failed ($LASTEXITCODE)"; return 2 }
    }
    foreach ($s in $Scripts + 'comun.ps1') { Copy-Item -LiteralPath (Join-Path $PSScriptRoot $s) -Destination $paquete -Force }
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'verify-install.ps1') -Destination $paquete -Force
    & (Join-Path $paquete $Script) @Parametros
    return $LASTEXITCODE
}
