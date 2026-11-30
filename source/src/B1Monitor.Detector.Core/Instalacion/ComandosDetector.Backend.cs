using System.Net;
using System.Net.Http.Headers;
using System.Security.Authentication;
using System.Text.Json;
using B1Monitor.Common.Conexion;
using B1Monitor.Common.Configuracion;
using B1Monitor.Common.Enroll;
using B1Monitor.Common.Salida;
using B1Monitor.Common.Tls;
using B1Monitor.Detector.Core.Config;

namespace B1Monitor.Detector.Core.Instalacion;

public sealed partial class ComandosDetector
{
    /// <summary>
    /// <c>probar-backend</c>: conecta y valida el certificado por huella; con código de alta, comprueba que sirve
    /// (<c>/api/enroll/check</c>, sin quemarlo); en modo manual (backend Python) solo conexión y token. Nada se escribe.
    /// </summary>
    private async Task<CodigoSalida> ProbarBackendAsync(ArgumentosComando a, Respuestas r, SalidaPasos s, CancellationToken ct)
    {
        if (!ValidarEmitiendo(r, s, todos: false, prefijo: "backend."))
        {
            return CodigoSalida.ErrorValidacion;
        }
        s.Inicio("conexion", $"Connecting to {r.BackendHost}:{r.BackendPuerto}.");
        return r.EsModoManual ? await ProbarManualAsync(a, r, s, ct).ConfigureAwait(false) : await ProbarConCodigoAsync(r, s, ct).ConfigureAwait(false);
    }

    private async Task<CodigoSalida> ProbarConCodigoAsync(Respuestas r, SalidaPasos s, CancellationToken ct)
    {
        var cadena = CadenaConexion.Crear(r.BackendHost, int.Parse(r.BackendPuerto), r.BackendHuella, r.BackendCodigo);
        s.OcultarSecreto(cadena.Codigo);
        using var cliente = new EnrollClient(cadena, entorno.OpcionesAlta);
        try
        {
            await cliente.ComprobarAsync(ct).ConfigureAwait(false);
            s.Ok("conexion", "The server answers and its certificate matches.");
            s.Ok("codigo", "The registration key is valid.");
        }
        catch (EnrollException e) when (e.Tipo == TipoErrorAlta.CodigoInvalido)
        {
            s.Ok("conexion", "The server answers and its certificate matches.");
            s.Error("codigo", e.Message);
            return CodigoSalida.ErrorValidacion;
        }
        catch (EnrollException e)
        {
            s.Error(e.Tipo == TipoErrorAlta.RespuestaInesperada ? "codigo" : "conexion", e.Message);
            return CodigoSalida.ErrorEjecucion;
        }
        await InformarVersionAsync(r, s, ct).ConfigureAwait(false);
        return s.CodigoValidacion();
    }

    private async Task<CodigoSalida> ProbarManualAsync(ArgumentosComando a, Respuestas r, SalidaPasos s, CancellationToken ct)
    {
        var token = new AlmacenToken(entorno.Fs, RutasDetector.Desde(r).Token).Leer() ?? (a.TokenStdin ? entorno.LeerEntrada()?.Trim() : null);
        if (string.IsNullOrEmpty(token))
        {
            s.Error("token", "No token. Pass it with --token-stdin (manual mode) or run 'alta' first.");
            return CodigoSalida.ErrorValidacion;
        }
        s.OcultarSecreto(token);
        using var http = CrearHttp(r);
        try
        {
            await InformarVersionAsync(r, s, ct, http).ConfigureAwait(false);
            // latido vacío del contrato; con Content-Length explícito (el backend no acepta chunked)
            var cuerpo = new ByteArrayContent("{\"events\":[],\"res\":[],\"services\":{},\"avail\":null}"u8.ToArray());
            cuerpo.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using var peticion = new HttpRequestMessage(HttpMethod.Post, "/api/ingest") { Content = cuerpo };
            peticion.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var respuesta = await http.SendAsync(peticion, ct).ConfigureAwait(false);
            switch (respuesta.StatusCode)
            {
                case HttpStatusCode.OK:
                    s.Ok("conexion", "The central server answers.");
                    s.Ok("token", "The central server accepts the token.");
                    return s.CodigoValidacion();
                case HttpStatusCode.Unauthorized:
                    s.Ok("conexion", "The central server answers.");
                    s.Error("token", "The central server rejects the token (401).");
                    return CodigoSalida.ErrorValidacion;
                default:
                    s.Error("conexion", $"The central server answered with status {(int)respuesta.StatusCode}.");
                    return CodigoSalida.ErrorEjecucion;
            }
        }
        catch (HttpRequestException e)
        {
            s.Error("conexion", MensajeDeConexion(r, e));
            return CodigoSalida.ErrorEjecucion;
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            s.Error("conexion", $"No answer from {r.BackendHost}:{r.BackendPuerto} in time.");
            return CodigoSalida.ErrorEjecucion;
        }
    }

    /// <summary><c>GET /api/version</c> si existe (el backend Python no lo tiene: se anota y se sigue).</summary>
    private async Task InformarVersionAsync(Respuestas r, SalidaPasos s, CancellationToken ct, HttpClient? existente = null)
    {
        using var propio = existente is null ? CrearHttp(r) : null;
        var http = existente ?? propio!;
        try
        {
            using var respuesta = await http.GetAsync("/api/version", ct).ConfigureAwait(false);
            if (!respuesta.IsSuccessStatusCode)
            {
                s.Ok("version", "The server does not offer /api/version (legacy backend): skipped.");
                return;
            }
            using var doc = JsonDocument.Parse(await respuesta.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            var version = doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("version", out var v) ? v.ToString() : "?";
            s.Ok("version", $"Server version: {version}.");
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
        {
            s.Aviso("version", "Could not read /api/version.");
        }
    }

    /// <summary>Cliente HTTP hacia el backend: con huella fijada si la hay; sin cifrar solo si el fichero lo permite (hacia este equipo).</summary>
    private static HttpClient CrearHttp(Respuestas r)
    {
        var manejador = new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false };
        if (r.BackendInseguro != "1")
        {
            manejador.SslOptions.RemoteCertificateValidationCallback = ValidacionTls.CrearCallback(r.BackendHuella);
        }
        var esquema = r.BackendInseguro == "1" ? "http" : "https";
        return new HttpClient(manejador) { BaseAddress = new Uri($"{esquema}://{r.BackendHost}:{r.BackendPuerto}"), Timeout = TimeSpan.FromSeconds(15) };
    }

    private static string MensajeDeConexion(Respuestas r, HttpRequestException e)
    {
        for (var i = e.InnerException; i is not null; i = i.InnerException)
        {
            if (i is AuthenticationException)
            {
                return "The server certificate does not match the given fingerprint.";
            }
        }
        return $"Could not connect to the backend {r.BackendHost}:{r.BackendPuerto}. Check that it is running and that the port is open.";
    }

    private static void QuitarMarcador(AlmacenToken almacen, bool creado)
    {
        if (creado)
        {
            almacen.Borrar();
        }
    }

    /// <summary>
    /// Si el backend registró otro nombre que el pedido, el <c>config.json</c> pasa a usar el suyo (es la identidad que conoce el
    /// token) y se avisa. Si su <c>ingest_url</c> difiere de la dirección configurada solo se avisa: el token no se redirige a un
    /// sitio cuya huella no se ha verificado (ADR 0007).
    /// </summary>
    private void ReconciliarConRespuestaDelBackend(RespuestaAlta alta, Respuestas r, RutasDetector rutas, SalidaPasos s)
    {
        var cfg = DetectorConfig.Leer(entorno.Fs.LeerTexto(rutas.Config));
        if (!string.IsNullOrEmpty(alta.Name) && alta.Name != r.Nombre)
        {
            s.Aviso("alta", $"The central server registered this detector as '{alta.Name}' instead of '{r.Nombre}'. config.json uses that name.");
            cfg.Name = alta.Name;
            entorno.Fs.EscribirTexto(rutas.Config, cfg.Serializar());
        }
        if (!string.IsNullOrEmpty(alta.IngestUrl) && !alta.IngestUrl.Equals(cfg.Push.BackendUrl, StringComparison.OrdinalIgnoreCase))
        {
            s.Aviso("alta", $"The central server reports another address ({alta.IngestUrl}) than the configured one ({cfg.Push.BackendUrl}). " +
                            "The configured one is kept. Edit push.backend_url in config.json if the new one is right.");
        }
    }

    /// <summary>
    /// <c>alta</c>: canjea el código (<c>POST /api/enroll</c>) y guarda el token con ACL restringida; o, en modo manual,
    /// guarda el token que llega por <c>--token-stdin</c>. No imprime nunca el código ni el token.
    /// </summary>
    private async Task<CodigoSalida> AltaAsync(ArgumentosComando a, Respuestas r, SalidaPasos s, CancellationToken ct)
    {
        if (!ValidarEmitiendo(r, s, todos: false, prefijo: "backend.") || !ValidarEmitiendo(r, s, todos: false, prefijo: "general.nombre"))
        {
            return CodigoSalida.ErrorValidacion;
        }
        var rutas = RutasDetector.Desde(r);
        if (!entorno.Fs.ExisteFichero(rutas.Config))
        {
            s.Error("alta", $"{rutas.Config} not found. Run 'init' first.");
            return CodigoSalida.ErrorValidacion;
        }
        var almacen = new AlmacenToken(entorno.Fs, rutas.Token);
        if (almacen.Leer() is not null && !a.Forzar)
        {
            s.Aviso("alta", "A token is already saved and will be used. Use --forzar to register again.");
            return CodigoSalida.CorrectoConAvisos;
        }

        // Antes de gastar el código se comprueba que el token se podrá guardar: si no, falla sin canjear nada.
        bool marcadorCreado;
        try
        {
            marcadorCreado = almacen.Preparar();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            s.Error("alta", $"Cannot write the token to {rutas.Token} ({e.Message}). Fix the permission or path and try again.");
            return CodigoSalida.ErrorEjecucion;
        }

        string token;
        RespuestaAlta? alta = null;
        if (r.EsModoManual)
        {
            token = (a.TokenStdin ? entorno.LeerEntrada() : null)?.Trim() ?? "";
            if (token.Length == 0)
            {
                QuitarMarcador(almacen, marcadorCreado);
                s.Error("alta", "In manual mode the token is passed on standard input with --token-stdin.");
                return CodigoSalida.ErrorValidacion;
            }
            s.OcultarSecreto(token);
        }
        else
        {
            var cadena = CadenaConexion.Crear(r.BackendHost, int.Parse(r.BackendPuerto), r.BackendHuella, r.BackendCodigo);
            s.Inicio("alta", $"Registering with {r.BackendHost}:{r.BackendPuerto}.");
            using var cliente = new EnrollClient(cadena, entorno.OpcionesAlta);
            try
            {
                alta = await cliente.CanjearAsync(r.Nombre, entorno.Version, ConfigDesdeRespuestas.NombresServicios(r), ct).ConfigureAwait(false);
                token = alta.Token;
                s.OcultarSecreto(token);
            }
            catch (EnrollException e)
            {
                QuitarMarcador(almacen, marcadorCreado);
                s.Error("alta", e.Message);
                return e.Tipo is TipoErrorAlta.CodigoInvalido or TipoErrorAlta.NombreEnUso ? CodigoSalida.ErrorValidacion : CodigoSalida.ErrorEjecucion;
            }
        }

        try
        {
            almacen.Guardar(token);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            QuitarMarcador(almacen, marcadorCreado);
            s.Error("alta", alta is null
                ? $"Could not save the token to {rutas.Token}: {e.Message}"
                : $"The central server registered '{alta.Name}' but the token could not be saved to {rutas.Token} ({e.Message}). " +
                  "Revoke the registration of '" + alta.Name + "' on the central server, then install again.");
            return CodigoSalida.ErrorEjecucion;
        }
        s.Ok("alta", $"Detector '{alta?.Name ?? r.Nombre}' registered. Token saved in {rutas.Token} (SYSTEM and Administrators only).");
        if (alta is not null)
        {
            ReconciliarConRespuestaDelBackend(alta, r, rutas, s);
        }
        return s.CodigoValidacion();
    }
}
