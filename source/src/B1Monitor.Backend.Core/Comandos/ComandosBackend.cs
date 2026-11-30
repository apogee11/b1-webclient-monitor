using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using B1Monitor.Backend.Core.Tls;
using B1Monitor.Common.Configuracion;
using B1Monitor.Common.Salida;
using B1Monitor.Common.Sistema;
using B1Monitor.Common.Validacion;

namespace B1Monitor.Backend.Core.Comandos;

/// <summary>Dónde deja cada cosa el backend instalado, derivado de las rutas del fichero de respuestas.</summary>
public sealed record RutasBackend(string Instalacion, string Datos, string Logs)
{
    public const string NombreDll = "B1Monitor.Backend.dll";

    /// <summary>Runtime .NET privado del paquete (dotnet.exe y sus bibliotecas, todo firmado por Microsoft).</summary>
    public string Dotnet => Path.Combine(Instalacion, "runtime", "dotnet.exe");

    /// <summary>Ensamblado gestionado del producto: se ejecuta con <see cref="Dotnet"/> (no hay .exe propio).</summary>
    public string Dll => Path.Combine(Instalacion, "app", NombreDll);

    public string Dist => Path.Combine(Instalacion, "app", "dist");

    public string Config => Path.Combine(Datos, "config.json");

    public string Tls => Path.Combine(Datos, "tls");

    public string BaseDatos => Path.Combine(Datos, "monitor.sqlite");

    public string Ajustes => Path.Combine(Datos, "runtime_settings.json");

    public static RutasBackend Desde(Respuestas r) => new(r.RutaInstalacion, r.RutaDatos, r.RutaLogs);
}

/// <summary>
/// Subcomandos de instalación del backend (PLAN C2, contrato exe-script de §1.3 / ADR 0009). Todos escriben el progreso con
/// <see cref="SalidaPasos"/> (texto o <c>--json</c>) y devuelven 0 correcto, 1 error de validación (no se hizo nada), 2 error de
/// ejecución (se deshizo lo posible) o 3 correcto con avisos. Rutas, nombre del servicio y puertos salen siempre del fichero de
/// respuestas. La contraseña de un .pfx llega por la entrada estándar y nunca llega a la salida. Es lo único que toca el
/// cortafuegos (una regla de entrada propia) y nunca nada de SAP.
/// </summary>
public sealed partial class ComandosBackend(EntornoBackend entorno)
{
    public const string NombreMostrado = "Seidor B1 Web Client Monitor – Servidor central";
    public const string ScriptDesinstalar = "seidor-sbo-webclient-monitor-central-server-uninstall.ps1";
    public const long TopeBdPorDefectoMb = Settings.MaxDbMbDefecto; // 1 GB (ADR 0006); antes 20000

    public async Task<int> EjecutarAsync(IReadOnlyList<string> args, CancellationToken ct = default)
    {
        var (a, error) = ArgumentosBackend.Analizar(args);
        if (a is null)
        {
            entorno.Consola.EscribirError($"{error} Usage: {ArgumentosBackend.Uso}");
            return (int)CodigoSalida.ErrorValidacion;
        }
        var salida = new SalidaPasos(entorno.Consola, a.Json);
        var r = Cargar(a, salida);
        if (r is null)
        {
            return (int)CodigoSalida.ErrorValidacion;
        }
        try
        {
            return (int)await Despachar(a, r, salida, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException
                                      or JsonException or ArgumentException or CertificadoException)
        {
            salida.Error(a.Comando, e.Message);
            return (int)CodigoSalida.ErrorEjecucion;
        }
    }

    private Task<CodigoSalida> Despachar(ArgumentosBackend a, Respuestas r, SalidaPasos s, CancellationToken ct)
    {
        if (r.Rol != Respuestas.Backend)
        {
            s.Error("general.rol", "This installer is for the central server. The role in the answers file must be 'backend'.");
            return Task.FromResult(CodigoSalida.ErrorValidacion);
        }
        return a.Comando switch
        {
            ArgumentosBackend.Validar => Task.FromResult(Validar(a, r, s)),
            ArgumentosBackend.Init => Task.FromResult(Init(a, r, s)),
            ArgumentosBackend.Cert => Task.FromResult(Cert(a, r, s)),
            ArgumentosBackend.InstallService => InstalarServicioAsync(r, s, ct),
            ArgumentosBackend.Uninstall => Task.FromResult(Desinstalar(a, r, s)),
            _ => EstadoAsync(r, s, ct),
        };
    }

    private Respuestas? Cargar(ArgumentosBackend a, SalidaPasos s)
    {
        if (string.IsNullOrWhiteSpace(a.Respuestas))
        {
            s.Error("respuestas", "Missing --respuestas <path.ini>.");
            return null;
        }
        if (!entorno.Fs.ExisteFichero(a.Respuestas))
        {
            s.Error("respuestas", $"Answers file {a.Respuestas} does not exist.");
            return null;
        }
        try
        {
            return Respuestas.Leer(entorno.Fs.LeerTexto(a.Respuestas));
        }
        catch (RespuestasInvalidasException e)
        {
            s.Error("respuestas", e.Message);
            return null;
        }
    }

    /// <summary>Nombre o IP con el que los detectores llegan a este servidor (va en el certificado y en la cadena de conexión).</summary>
    public static string HostPublico(Respuestas r) => r.ServidorHostPublico.Length > 0 ? r.ServidorHostPublico : Environment.MachineName;

    /// <summary>Cuenta con la que corre la tarea del servidor central: LOCAL SERVICE (sin privilegios de administrador, sin contraseña).</summary>
    public static string CuentaServicio(Respuestas r) => @"NT AUTHORITY\LOCAL SERVICE";

    /// <summary>
    /// Valida el fichero y emite los hallazgos que no son «ok» (todos con <paramref name="todos"/>). Además de las reglas del
    /// validador común: servicio ya instalado, carpetas escribibles, .pfx y contraseña, datos conservados, espacio y tamaños.
    /// Devuelve true si no hay errores.
    /// </summary>
    private bool ValidarEmitiendo(Respuestas r, SalidaPasos s, bool todos, string? contrasenaPfx = null, bool comprobarPfx = true)
    {
        var errores = false;
        void Emitir(Hallazgo h)
        {
            errores |= h.Nivel == NivelValidacion.Error;
            if (todos || h.Nivel != NivelValidacion.Ok)
            {
                s.Hallazgo(h);
            }
        }

        foreach (var h in ValidadorRespuestas.Validar(r, entorno.Sonda))
        {
            Emitir(h);
        }
        if (ValidadorRespuestas.NombreServicioValido(r.NombreServicio) && entorno.Servicios.Estado(r.NombreServicio) != EstadoServicio.NoExiste)
        {
            Emitir(Hallazgo.Error("instalacion", $"The central server is already installed ({r.NombreServicio}). " +
                $"Run {ScriptDesinstalar} first. It keeps the data unless you ask it to delete it."));
        }
        if (ValidadorRespuestas.CarpetaAbsolutaValida(r.RutaDatos) && !entorno.Fs.PuedeEscribir(r.RutaDatos))
        {
            Emitir(Hallazgo.Error("general.ruta_datos", $"Cannot write to {r.RutaDatos}."));
        }
        if (ValidadorRespuestas.CarpetaAbsolutaValida(r.RutaInstalacion) && !entorno.Fs.PuedeEscribir(r.RutaInstalacion))
        {
            Emitir(Hallazgo.Error("general.ruta_instalacion", $"Cannot write to {r.RutaInstalacion}."));
        }
        foreach (var h in ValidadorRespuestas.CarpetasAjenas(r))
        {
            Emitir(h);
        }
        if (comprobarPfx && r.ServidorCertificado == Respuestas.Pfx && r.ServidorRutaPfx.Length > 0)
        {
            ValidarPfx(r, contrasenaPfx, Emitir);
        }
        if (ValidadorRespuestas.CarpetaAbsolutaValida(r.RutaDatos) && entorno.Fs.ExisteFichero(RutasBackend.Desde(r).BaseDatos))
        {
            Emitir(Hallazgo.Aviso("datos", $"Existing data found in {r.RutaDatos}. It will be reused. " +
                "To start clean, uninstall and delete the data first."));
        }
        return !errores;
    }

    private void ValidarPfx(Respuestas r, string? contrasena, Action<Hallazgo> emitir)
    {
        if (!entorno.Fs.ExisteFichero(r.ServidorRutaPfx))
        {
            emitir(Hallazgo.Error("servidor.ruta_pfx", $"File not found: {r.ServidorRutaPfx}"));
            return;
        }
        if (contrasena is null)
        {
            emitir(Hallazgo.Aviso("servidor.pfx_contrasena", "Password not checked yet."));
            return;
        }
        try
        {
            entorno.Certificados.ComprobarPfx(r.ServidorRutaPfx, contrasena);
            emitir(Hallazgo.Ok("servidor.pfx_contrasena", "The .pfx opens with this password and can be used for HTTPS."));
        }
        catch (CertificadoException e)
        {
            emitir(Hallazgo.Error(e.Message.StartsWith("The .pfx password", StringComparison.Ordinal) ? "servidor.pfx_contrasena" : "servidor.ruta_pfx", e.Message));
        }
    }

    /// <summary><c>validar</c>: solo lectura. Errores bloquean (1); avisos no (3).</summary>
    private CodigoSalida Validar(ArgumentosBackend a, Respuestas r, SalidaPasos s)
    {
        var contrasena = a.PfxStdin ? entorno.LeerEntrada() : null;
        s.OcultarSecreto(contrasena);
        ValidarEmitiendo(r, s, todos: true, contrasena);
        foreach (var clave in r.ClavesDesconocidas)
        {
            s.Aviso(clave, "Unknown key. Ignored.");
        }
        return s.CodigoValidacion();
    }

    /// <summary><c>init</c>: carpetas con ACL restringida, <c>config.json</c>, ajustes y certificado. No escribe nada si hay errores.</summary>
    private CodigoSalida Init(ArgumentosBackend a, Respuestas r, SalidaPasos s)
    {
        var contrasena = a.PfxStdin ? entorno.LeerEntrada() : null;
        s.OcultarSecreto(contrasena);
        if (r.ServidorCertificado == Respuestas.Pfx && string.IsNullOrEmpty(contrasena))
        {
            s.Error("servidor.pfx_contrasena", "A .pfx certificate needs its password (--pfx-stdin).");
            s.Error("init", "Nothing was changed. Fix the errors above.");
            return CodigoSalida.ErrorValidacion;
        }
        if (!ValidarEmitiendo(r, s, todos: false, contrasena))
        {
            s.Error("init", "Nothing was changed. Fix the errors above.");
            return CodigoSalida.ErrorValidacion;
        }
        var rutas = RutasBackend.Desde(r);

        s.Inicio("carpetas", "Creating folders (SYSTEM and Administrators only).");
        foreach (var carpeta in new[] { rutas.Instalacion, rutas.Datos, rutas.Logs })
        {
            entorno.Fs.CrearDirectorio(carpeta);
            entorno.Fs.RestringirAcceso(carpeta);
        }
        s.Ok("carpetas", $"Folders created: {rutas.Instalacion} and {rutas.Datos}.");

        s.Inicio("config", $"Writing {rutas.Config}.");
        EscribirConfig(r, rutas);
        s.Ok("config", $"Configuration saved. HTTPS port {r.ServidorPuerto.Trim()}. Detectors connect to '{HostPublico(r)}'.");

        EscribirAjustes(r, rutas, s);
        PrepararCertificado(r, rutas, contrasena, s, renovar: false, cuenta: null);
        return s.HuboAviso ? CodigoSalida.CorrectoConAvisos : CodigoSalida.Correcto;
    }

    private void EscribirConfig(Respuestas r, RutasBackend rutas)
    {
        var cfg = entorno.Fs.ExisteFichero(rutas.Config) && JsonNode.Parse(entorno.Fs.LeerTexto(rutas.Config)) is JsonObject previo ? previo : new JsonObject();
        cfg["listen_host"] = "0.0.0.0";
        cfg["listen_port"] = int.Parse(r.ServidorPuerto.Trim(), CultureInfo.InvariantCulture);
        cfg["data_dir"] = rutas.Datos;
        cfg["public_host"] = HostPublico(r);
        cfg["tls"] = new JsonObject { ["enabled"] = true, ["dir"] = "tls" };
        entorno.Fs.EscribirTexto(rutas.Config, cfg.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    private void EscribirAjustes(Respuestas r, RutasBackend rutas, SalidaPasos s)
    {
        if (entorno.Fs.ExisteFichero(rutas.Ajustes))
        {
            s.Ok("ajustes", "Existing settings kept. Change them in the web UI.");
            return;
        }
        var segundos = int.Parse(r.ServidorRetencionDias, CultureInfo.InvariantCulture) * 86400L;
        entorno.Fs.EscribirTexto(rutas.Ajustes, $"{{\"retention_seconds\": {segundos}}}");
        s.Ok("ajustes", $"History kept for {r.ServidorRetencionDias} days.");
    }

    private void PrepararCertificado(Respuestas r, RutasBackend rutas, string? contrasena, SalidaPasos s, bool renovar, string? cuenta)
    {
        var host = HostPublico(r);
        var nombres = IPAddress.TryParse(host.Trim('[', ']'), out _) ? [] : new[] { host };
        var ips = IPAddress.TryParse(host.Trim('[', ']'), out _) ? new[] { host.Trim('[', ']') } : [];
        s.Inicio("certificado", r.ServidorCertificado == Respuestas.Pfx ? "Importing the .pfx certificate." : "Creating the self-signed certificate.");
        var (huella, caduca) = r.ServidorCertificado == Respuestas.Pfx
            ? entorno.Certificados.ImportarPfx(r.ServidorRutaPfx, contrasena ?? "", rutas.Tls, cuenta)
            : entorno.Certificados.Autofirmado(rutas.Tls, nombres, ips, cuenta, renovar);
        s.Ok("certificado", $"Certificate ready ({(r.ServidorCertificado == Respuestas.Pfx ? "imported" : "self-signed")}, fingerprint {huella[..16]}..., expires {caduca.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}).");
    }

    /// <summary>
    /// <c>cert</c>: sin opciones, muestra el estado del certificado. <c>--renovar</c> genera otro autofirmado (cambia la huella: los
    /// detectores ya instalados dejan de confiar hasta darse de alta con una cadena nueva); con <c>--pfx-stdin</c> importa el
    /// .pfx indicado en la ruta de respuestas.
    /// </summary>
    private CodigoSalida Cert(ArgumentosBackend a, Respuestas r, SalidaPasos s)
    {
        var rutas = RutasBackend.Desde(r);
        var contrasena = a.PfxStdin ? entorno.LeerEntrada() : null;
        s.OcultarSecreto(contrasena);
        if (!ValidadorRespuestas.CarpetaAbsolutaValida(r.RutaDatos))
        {
            s.Error("general.ruta_datos", "The data folder is not valid.");
            return CodigoSalida.ErrorValidacion;
        }
        if (a.PfxStdin || a.Renovar)
        {
            if (a.PfxStdin && (r.ServidorRutaPfx.Length == 0 || string.IsNullOrEmpty(contrasena)))
            {
                s.Error("servidor.ruta_pfx", "To import, the answers need the .pfx path and its password on standard input.");
                return CodigoSalida.ErrorValidacion;
            }
            var cuenta = entorno.Servicios.Estado(r.NombreServicio) != EstadoServicio.NoExiste ? CuentaServicio(r) : null;
            r.ServidorCertificado = a.PfxStdin ? Respuestas.Pfx : Respuestas.AutoFirmado;
            PrepararCertificado(r, rutas, contrasena, s, renovar: a.Renovar, cuenta);
            if (entorno.Servicios.Estado(r.NombreServicio) != EstadoServicio.NoExiste)
            {
                s.Aviso("certificado", "Restart the service to use the new certificate. Detectors must be installed again because the fingerprint changed.");
            }
            return s.CodigoValidacion();
        }
        var estado = entorno.Certificados.Estado(rutas.Tls);
        if (!estado.Existe)
        {
            s.Error("certificado", $"No certificate in {rutas.Tls}.");
            return CodigoSalida.ErrorEjecucion;
        }
        s.Ok("certificado", $"SHA-256 fingerprint {estado.Huella}; expires {estado.NotAfter!.Value.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}.");
        return CodigoSalida.Correcto;
    }
}
