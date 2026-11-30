using System.Globalization;
using System.Text.Json;
using B1Monitor.Common.Conexion;
using B1Monitor.Common.Configuracion;
using B1Monitor.Common.Salida;
using B1Monitor.Common.Sistema;
using B1Monitor.Common.Validacion;
using B1Monitor.Detector.Core.Config;

namespace B1Monitor.Detector.Core.Instalacion;

/// <summary>
/// Subcomandos de instalación del detector (PLAN A17, contrato exe-instalador de §1.3 / ADR 0008). Todos escriben el
/// progreso con <see cref="SalidaPasos"/> (texto o <c>--json</c>) y devuelven 0 correcto, 1 error de validación (no se
/// hizo nada), 2 error de ejecución (se deshizo lo posible) o 3 correcto con avisos. Rutas, nombre del servicio y puertos
/// salen siempre del fichero de respuestas. El código de alta y el token nunca llegan a la salida.
/// </summary>
public sealed partial class ComandosDetector(EntornoComando entorno)
{
    public const string NombreMostrado = "Seidor B1 Web Client Monitor – Detector";

    public const string ScriptDesinstalar = "seidor-sbo-webclient-monitor-services-uninstall.ps1";

    public async Task<int> EjecutarAsync(IReadOnlyList<string> args, CancellationToken ct = default)
    {
        var (a, error) = ArgumentosComando.Analizar(args);
        if (a is null)
        {
            entorno.Consola.EscribirError($"{error} Usage: {ArgumentosComando.Uso}");
            return (int)CodigoSalida.ErrorValidacion;
        }
        var salida = new SalidaPasos(entorno.Consola, a.Json);
        if (a.Comando == ArgumentosComando.AnalizarCadena)
        {
            return (int)AnalizarCadena(a, salida);
        }
        if (a.Comando == ArgumentosComando.HuellaBackend)
        {
            return (int)await ResolverBackendAsync(a, salida, ct).ConfigureAwait(false);
        }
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
                                      or JsonException or ArgumentException)
        {
            salida.Error(a.Comando, e.Message);
            return (int)CodigoSalida.ErrorEjecucion;
        }
    }

    /// <summary>
    /// <c>analizar-cadena --cadena-stdin</c>: interpreta la cadena de conexión pegada (una línea por la entrada estándar) para que
    /// la ventana rellene servidor, puerto, huella y código. Con <c>--json</c> el evento lleva además esos cuatro campos; es la
    /// única salida del detector que devuelve el código de alta, y solo a quien lo ha pegado.
    /// </summary>
    private CodigoSalida AnalizarCadena(ArgumentosComando a, SalidaPasos s)
    {
        if (!a.CadenaStdin)
        {
            s.Error("cadena", "Missing --cadena-stdin: the string is passed on standard input.");
            return CodigoSalida.ErrorValidacion;
        }
        var texto = entorno.LeerEntrada();
        CadenaConexion cadena;
        try
        {
            cadena = CadenaConexion.Analizar(texto);
        }
        catch (CadenaConexionInvalidaException e)
        {
            s.Error("cadena", e.Message);
            return CodigoSalida.ErrorValidacion;
        }
        var mensaje = $"Valid string: server {cadena.Host}:{cadena.Puerto}.";
        if (a.Json)
        {
            entorno.Consola.EscribirLinea(JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["paso"] = "cadena", ["estado"] = "ok", ["mensaje"] = mensaje, ["host"] = cadena.Host,
                ["puerto"] = cadena.Puerto.ToString(CultureInfo.InvariantCulture), ["huella"] = cadena.Huella, ["codigo"] = cadena.Codigo,
            }));
        }
        else
        {
            s.Ok("cadena", mensaje);
        }
        return CodigoSalida.Correcto;
    }

    public const int PuertoBackendPorDefecto = 8899;

    /// <summary>
    /// <c>huella-backend --url https://servidor[:puerto]</c>: confianza en el primer uso. Lee la huella del certificado del
    /// servidor central (solo el apretón TLS, sin enviar datos) para que el instalador la fije en la configuración. Con
    /// <c>--json</c> el evento lleva <c>host</c>, <c>puerto</c> y <c>huella</c>. Sin puerto en la URL se usa el 8899.
    /// </summary>
    private async Task<CodigoSalida> ResolverBackendAsync(ArgumentosComando a, SalidaPasos s, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(a.Url) || !Uri.TryCreate(a.Url.Trim(), UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps || url.Host.Length == 0)
        {
            s.Error("backend", "Missing --url, or it is not a valid https://server[:port] address.");
            return CodigoSalida.ErrorValidacion;
        }
        var puerto = url.IsDefaultPort && !url.Authority.EndsWith(":443", StringComparison.Ordinal) ? PuertoBackendPorDefecto : url.Port;
        var host = url.HostNameType == UriHostNameType.IPv6 ? url.Host.Trim('[', ']') : url.Host;
        string huella;
        try
        {
            huella = await entorno.ObtenerHuella(host, puerto, ct).ConfigureAwait(false);
        }
        catch (InvalidOperationException e)
        {
            s.Error("backend", e.Message);
            return CodigoSalida.ErrorEjecucion;
        }
        var mensaje = $"Central server {host}:{puerto}: certificate fingerprint {huella} (it will be pinned on install: trust on first use).";
        if (a.Json)
        {
            entorno.Consola.EscribirLinea(JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["paso"] = "backend", ["estado"] = "ok", ["mensaje"] = mensaje, ["host"] = host,
                ["puerto"] = puerto.ToString(CultureInfo.InvariantCulture), ["huella"] = huella,
            }));
        }
        else
        {
            s.Ok("backend", mensaje);
        }
        return CodigoSalida.Correcto;
    }

    private Task<CodigoSalida> Despachar(ArgumentosComando a, Respuestas r, SalidaPasos s, CancellationToken ct)
    {
        if (r.Rol != Respuestas.Detector)
        {
            s.Error("general.rol", "This installer is for the detector. The role in the answers file must be 'detector'.");
            return Task.FromResult(CodigoSalida.ErrorValidacion);
        }
        return a.Comando switch
        {
            ArgumentosComando.Validar => Task.FromResult(Validar(r, s)),
            ArgumentosComando.Init => Task.FromResult(Init(r, s)),
            ArgumentosComando.ProbarBackend => ProbarBackendAsync(a, r, s, ct),
            ArgumentosComando.Alta => AltaAsync(a, r, s, ct),
            ArgumentosComando.InstallService => InstalarServicioAsync(r, s, ct),
            ArgumentosComando.Uninstall => Task.FromResult(Desinstalar(a, r, s)),
            _ => EstadoAsync(r, s, ct),
        };
    }

    private Respuestas? Cargar(ArgumentosComando a, SalidaPasos s)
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
            var r = Respuestas.Leer(entorno.Fs.LeerTexto(a.Respuestas));
            s.OcultarSecreto(r.BackendCodigo);
            return r;
        }
        catch (RespuestasInvalidasException e)
        {
            s.Error("respuestas", e.Message);
            return null;
        }
    }

    /// <summary>
    /// Valida el fichero y emite los hallazgos que no son «ok» (o todos con <paramref name="todos"/>). Con
    /// <paramref name="instalacionNueva"/>, un servicio ya instalado es un error. True si no hay errores.
    /// </summary>
    private bool ValidarEmitiendo(Respuestas r, SalidaPasos s, bool todos, string? prefijo = null, bool instalacionNueva = false)
    {
        var hallazgos = ValidadorRespuestas.Validar(r, entorno.Sonda).Concat(ValidarSistema(r, instalacionNueva))
            .Where(h => prefijo is null || h.Campo.StartsWith(prefijo, StringComparison.Ordinal));
        var errores = false;
        foreach (var h in hallazgos)
        {
            errores |= h.Nivel == NivelValidacion.Error;
            if (todos || h.Nivel != NivelValidacion.Ok)
            {
                s.Hallazgo(h);
            }
        }
        return !errores;
    }

    /// <summary>Lo que depende del equipo y no del fichero: servicio ya instalado y carpetas escribibles.</summary>
    private IEnumerable<Hallazgo> ValidarSistema(Respuestas r, bool instalacionNueva)
    {
        if (instalacionNueva && ValidadorRespuestas.NombreServicioValido(r.NombreServicio)
            && entorno.Servicios.Estado(r.NombreServicio) != EstadoServicio.NoExiste)
        {
            yield return Hallazgo.Error("instalacion", $"The detector is already installed ({r.NombreServicio}). " +
                $"Run {ScriptDesinstalar} first. It keeps the data unless you ask it to delete it.");
        }
        foreach (var h in ValidadorRespuestas.CarpetasAjenas(r))
        {
            yield return h;
        }
        foreach (var (campo, ruta) in new[] { ("general.ruta_instalacion", r.RutaInstalacion), ("general.ruta_datos", r.RutaDatos), ("general.ruta_logs", r.RutaLogs) })
        {
            if (ValidadorRespuestas.CarpetaAbsolutaValida(ruta) && !entorno.Fs.PuedeEscribir(ruta))
            {
                yield return Hallazgo.Error(campo, $"Cannot write to {ruta}.");
            }
        }
    }

    /// <summary><c>validar</c>: solo lectura. Errores bloquean (1); un puerto que no escucha solo avisa (3).</summary>
    private CodigoSalida Validar(Respuestas r, SalidaPasos s)
    {
        ValidarEmitiendo(r, s, todos: true, instalacionNueva: true);
        if (ValidadorRespuestas.CarpetaAbsolutaValida(r.RutaDatos) && DatosConservados(RutasDetector.Desde(r)))
        {
            s.Aviso("datos", $"Existing data found in {r.RutaDatos}. It will be reused, including the saved token. " +
                             "To start clean, uninstall and delete the data first.");
        }
        if (int.TryParse(r.ApiPuerto, out var api) && entorno.Sonda.Escucha(api)
            && entorno.Servicios.Estado(r.NombreServicio) == EstadoServicio.NoExiste)
        {
            s.Hallazgo(Hallazgo.Aviso("general.api_puerto", $"Port {api} is already in use by another process."));
        }
        foreach (var clave in r.ClavesDesconocidas)
        {
            s.Aviso(clave, "Unknown key. Ignored.");
        }
        return s.CodigoValidacion();
    }

    private bool DatosConservados(RutasDetector rutas) =>
        new[] { rutas.Config, rutas.Token, rutas.BaseDatos }.Any(entorno.Fs.ExisteFichero);

    /// <summary><c>init</c>: carpetas con ACL restringida y <c>config.json</c> (sin token). No escribe nada si hay errores.</summary>
    private CodigoSalida Init(Respuestas r, SalidaPasos s)
    {
        if (!ValidarEmitiendo(r, s, todos: false, instalacionNueva: true))
        {
            s.Error("init", "Nothing was changed. Fix the errors above.");
            return CodigoSalida.ErrorValidacion;
        }
        var rutas = RutasDetector.Desde(r);

        s.Inicio("carpetas", "Creating folders (SYSTEM and Administrators only).");
        foreach (var carpeta in new[] { rutas.Instalacion, rutas.Datos, rutas.Logs })
        {
            entorno.Fs.CrearDirectorio(carpeta);
            entorno.Fs.RestringirAcceso(carpeta);
        }
        s.Ok("carpetas", $"Folders created: {rutas.Instalacion} and {rutas.Datos}.");

        s.Inicio("config", $"Writing {rutas.Config}.");
        var cfg = entorno.Fs.ExisteFichero(rutas.Config) ? DetectorConfig.Leer(entorno.Fs.LeerTexto(rutas.Config)) : new DetectorConfig();
        ConfigDesdeRespuestas.Aplicar(cfg, r, rutas);
        entorno.Fs.EscribirTexto(rutas.Config, cfg.Serializar());
        var servicios = ConfigDesdeRespuestas.NombresServicios(r);
        s.Ok("config", $"Configuration saved. Watching {servicios.Count} services.");
        return s.HuboAviso ? CodigoSalida.CorrectoConAvisos : CodigoSalida.Correcto;
    }
}
