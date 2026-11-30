# comun.ps1 - biblioteca comun de los scripts de instalacion y desinstalacion. PowerShell 5.1.
# No se ejecuta sola: cada script la carga con   . (Join-Path $PSScriptRoot 'comun.ps1')
# Los scripts NO contienen logica de negocio: recogen valores, escriben respuestas.ini, invocan el exe .NET
# (subcomandos con --json) y pintan lo que devuelve. Toda regla de validacion vive en el exe.

# Clave de alta COMPARTIDA por defecto (UAT): fija, reutilizable y sin caducidad. La usan por igual el instalador del servidor
# central (que la registra) y el del detector (que la presenta); se cambia con -ClaveAlta en ambos. Formato XXXX-XXXX-XXXX
# (letras y numeros, sin I, L, O ni U). Quien la conozca y llegue al puerto del servidor central puede dar de alta un detector:
# es una comodidad de UAT, no un secreto fuerte (ver docs\operations.md, riesgos).
$script:ClaveAltaPorDefecto = 'SE1D-0RB1-M0N1'

$script:UmbralValidacionMs = 250
$script:VentanaActiva = $false
$script:ValidarAlSalir = $false
$script:LlamadasValidacion = 0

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
        if ($PSBoundParameters.ContainsKey('Entrada')) { $p.StandardInput.WriteLine($Entrada) }
        $p.StandardInput.Close()
        $errores = $p.StandardError.ReadToEndAsync()
        $eventos = New-Object System.Collections.ArrayList
        while ($null -ne ($linea = $p.StandardOutput.ReadLine())) {
            $linea = $linea.TrimStart([char]0xFEFF)
            if ($linea.Trim().Length -eq 0) { continue }
            $ev = $null
            try { $ev = $linea | ConvertFrom-Json -ErrorAction Stop } catch { $ev = $null }
            if ($null -eq $ev -or -not ($ev.PSObject.Properties.Name -contains 'paso')) {
                $ev = [pscustomobject]@{ paso = 'salida'; estado = 'ok'; mensaje = $linea }
            }
            [void]$eventos.Add($ev)
            if ($AlEvento) { & $AlEvento $ev }
            if ($script:VentanaActiva) { [System.Windows.Forms.Application]::DoEvents() }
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
    huella = 'Certificate fingerprint'; ruta_pfx = '.pfx file'; pfx_contrasena = '.pfx password'; host_publico = 'Server address'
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
    $null = & schtasks.exe /Query /TN $Nombre 2>&1
    return ($LASTEXITCODE -eq 0)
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

# ---------------------------------------------------------------- validacion en vivo

# Registra lo que tardo una llamada a validar. Si pasa de 250 ms, la validacion pasa a hacerse al salir del campo.
function Register-CosteValidacion {
    param([long]$Milisegundos)
    $script:UltimoCosteValidacionMs = $Milisegundos
    $script:LlamadasValidacion++
    # La primera llamada paga el arranque en frio del exe (extraccion, antivirus): no cuenta para decidir.
    if ($script:LlamadasValidacion -gt 1) { $script:ValidarAlSalir = ($Milisegundos -gt $script:UmbralValidacionMs) }
}

# ---------------------------------------------------------------- tema y ventana base (WinForms)

function Get-TemaMonitor {
    param([string]$CarpetaMarca)
    Add-Type -AssemblyName System.Drawing
    $t = @{
        fondo = '#FFFFFF'; texto = '#1F2933'; acento = '#0A3D62'; acentoTexto = '#FFFFFF'; borde = '#C5CCD3'
        error = '#C00000'; aviso = '#B36B00'; correcto = '#007A00'
        fuenteNormal = 'Segoe UI'; fuenteTitulo = 'Segoe UI'; fuenteMono = 'Consolas'; tamano = 9
        banner = $null; logo = $null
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
            if ($j.imagenes.banner) { $t.banner = Join-Path $CarpetaMarca ([string]$j.imagenes.banner) }
            if ($j.imagenes.logo) { $t.logo = Join-Path $CarpetaMarca ([string]$j.imagenes.logo) }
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
        Banner = (Import-ImagenSinBloqueo $t.banner)
    }
}

# Carga una imagen sin dejar el fichero abierto (para poder borrar la carpeta despues).
function Import-ImagenSinBloqueo {
    param([string]$Ruta)
    if (-not $Ruta -or -not (Test-Path -LiteralPath $Ruta)) { return $null }
    $bytes = [System.IO.File]::ReadAllBytes($Ruta)
    $ms = New-Object System.IO.MemoryStream (, $bytes)
    return [System.Drawing.Image]::FromStream($ms)
}

# Crea la ventana: cabecera con el banner y el nombre del producto, zona de contenido (con scroll), botones y registro.
# Devuelve @{ Form; Tema; Contenido; Registro; BotonPrincipal; BotonCerrar; Aviso }.
function New-VentanaMonitor {
    param(
        [Parameter(Mandatory)][string]$Titulo,
        [Parameter(Mandatory)][string]$Producto,
        [Parameter(Mandatory)][string]$CarpetaMarca,
        [Parameter(Mandatory)][string]$TextoBoton,
        [int]$Ancho = 940,
        [int]$Alto = 820
    )
    Add-Type -AssemblyName System.Windows.Forms
    Add-Type -AssemblyName System.Drawing
    [System.Windows.Forms.Application]::EnableVisualStyles()
    $tema = Get-TemaMonitor $CarpetaMarca

    $form = New-Object System.Windows.Forms.Form
    $form.Text = $Titulo
    $form.StartPosition = 'CenterScreen'
    $form.ClientSize = New-Object System.Drawing.Size $Ancho, $Alto
    $form.MinimumSize = New-Object System.Drawing.Size 760, 560
    $form.BackColor = $tema.Fondo
    $form.ForeColor = $tema.Texto
    $form.Font = $tema.FuenteNormal

    $cabecera = New-Object System.Windows.Forms.Panel
    $cabecera.Dock = 'Top'
    $cabecera.Height = 76
    $cabecera.BackColor = $tema.Acento
    if ($tema.Banner) {
        $banner = New-Object System.Windows.Forms.PictureBox
        $banner.Image = $tema.Banner
        $banner.SizeMode = 'Zoom'
        $banner.Dock = 'Top'
        $banner.Height = 44
        $cabecera.Controls.Add($banner)
    }
    $nombre = New-Object System.Windows.Forms.Label
    $nombre.Text = $Producto
    $nombre.Font = $tema.FuenteTitulo
    $nombre.ForeColor = $tema.AcentoTexto
    $nombre.Dock = 'Fill'
    $nombre.TextAlign = 'MiddleLeft'
    $nombre.Padding = New-Object System.Windows.Forms.Padding 12, 0, 0, 0
    $cabecera.Controls.Add($nombre)
    $nombre.BringToFront()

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
    $botones.Height = 48
    $botones.Width = $Ancho
    $principal = New-Object System.Windows.Forms.Button
    $principal.Text = $TextoBoton
    $principal.Name = 'botonPrincipal'
    $principal.Size = New-Object System.Drawing.Size 150, 32
    $principal.Anchor = 'Top,Right'
    $principal.Location = New-Object System.Drawing.Point ($Ancho - 330), 8
    $principal.Enabled = $false
    $cerrar = New-Object System.Windows.Forms.Button
    $cerrar.Text = 'Close'
    $cerrar.Name = 'botonCerrar'
    $cerrar.Size = New-Object System.Drawing.Size 150, 32
    $cerrar.Anchor = 'Top,Right'
    $cerrar.Location = New-Object System.Drawing.Point ($Ancho - 170), 8
    $cerrar.Add_Click({ $this.FindForm().Close() })
    $aviso = New-Object System.Windows.Forms.Label
    $aviso.Name = 'avisoGeneral'
    $aviso.AutoSize = $false
    $aviso.Location = New-Object System.Drawing.Point 12, 4
    $aviso.Size = New-Object System.Drawing.Size ($Ancho - 360), 40
    $aviso.Anchor = 'Top,Left,Right'
    $aviso.TextAlign = 'MiddleLeft'
    $botones.Controls.AddRange(@($aviso, $principal, $cerrar))

    $contenido = New-Object System.Windows.Forms.Panel
    $contenido.Dock = 'Fill'
    $contenido.AutoScroll = $true
    $contenido.Padding = New-Object System.Windows.Forms.Padding 12

    $form.Controls.Add($contenido)
    $form.Controls.Add($registro)
    $form.Controls.Add($botones)
    $form.Controls.Add($cabecera)
    $contenido.BringToFront()
    $form.AcceptButton = $null

    return [pscustomobject]@{
        Form = $form; Tema = $tema; Contenido = $contenido; Registro = $registro
        BotonPrincipal = $principal; BotonCerrar = $cerrar; Aviso = $aviso
    }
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
    param([scriptblock]$Accion, [int]$Retardo = 180)
    $t = New-Object System.Windows.Forms.Timer
    $t.Interval = $Retardo
    $t.Add_Tick({ $this.Stop(); & $this.Tag }.GetNewClosure())
    $t.Tag = $Accion
    return $t
}

# Enlaza un campo con la validacion: en vivo mientras se escribe (si validar es rapido) o al salir del campo.
function Register-ValidacionCampo {
    param([System.Windows.Forms.Control]$Control, $Temporizador)
    $Control.Add_TextChanged({ if (-not $script:ValidarAlSalir) { $Temporizador.Stop(); $Temporizador.Start() } }.GetNewClosure())
    $Control.Add_Leave({ $Temporizador.Stop(); $Temporizador.Start() }.GetNewClosure())
}

# Etiqueta de rotulo y etiqueta de estado alineadas en una rejilla de tres columnas (rotulo | control | estado).
function Add-FilaFormulario {
    param(
        [Parameter(Mandatory)][System.Windows.Forms.TableLayoutPanel]$Tabla,
        [Parameter(Mandatory)][AllowEmptyString()][string]$Rotulo,
        [Parameter(Mandatory)][System.Windows.Forms.Control]$Control,
        $Tema,
        [string]$Ayuda
    )
    $Tabla.RowCount++
    [void]$Tabla.RowStyles.Add((New-Object System.Windows.Forms.RowStyle ([System.Windows.Forms.SizeType]::AutoSize)))
    $et = New-Object System.Windows.Forms.Label
    $et.Text = $Rotulo
    $et.AutoSize = $true
    $et.Anchor = 'Left'
    $et.Margin = New-Object System.Windows.Forms.Padding 0, 6, 8, 6
    $estado = New-Object System.Windows.Forms.Label
    $estado.AutoSize = $true
    $estado.MaximumSize = New-Object System.Drawing.Size 330, 0
    $estado.Anchor = 'Left'
    $estado.Margin = New-Object System.Windows.Forms.Padding 8, 6, 0, 6
    $Control.Margin = New-Object System.Windows.Forms.Padding 0, 3, 0, 3
    $fila = $Tabla.RowCount - 1
    $Tabla.Controls.Add($et, 0, $fila)
    $Tabla.Controls.Add($Control, 1, $fila)
    $Tabla.Controls.Add($estado, 2, $fila)
    if ($Ayuda) {
        $tip = $Tabla.Tag
        if ($tip -is [System.Windows.Forms.ToolTip]) { $tip.SetToolTip($Control, $Ayuda) }
    }
    return $estado
}

# Tabla de tres columnas lista para Add-FilaFormulario.
function New-TablaFormulario {
    $t = New-Object System.Windows.Forms.TableLayoutPanel
    $t.Dock = 'Top'
    $t.AutoSize = $true
    $t.AutoSizeMode = 'GrowAndShrink'
    $t.ColumnCount = 3
    [void]$t.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle ([System.Windows.Forms.SizeType]::Absolute), 190))
    [void]$t.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle ([System.Windows.Forms.SizeType]::Percent), 100))
    [void]$t.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle ([System.Windows.Forms.SizeType]::Absolute), 340))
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
