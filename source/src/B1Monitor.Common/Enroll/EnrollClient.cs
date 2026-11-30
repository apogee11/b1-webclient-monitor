using System.Net;
using System.Net.Http.Json;
using System.Security.Authentication;
using B1Monitor.Common.Conexion;
using B1Monitor.Common.Tls;

namespace B1Monitor.Common.Enroll;

/// <summary>
/// Cliente del alta de detectores (ADR 0006). Habla HTTPS con el backend de una <see cref="CadenaConexion"/> y solo
/// acepta el certificado cuya huella lleva la cadena: si no coincide, el apretón TLS falla y el código no llega a
/// enviarse. Los mensajes de error nunca incluyen el código ni el token.
/// </summary>
public sealed class EnrollClient : IDisposable
{
    private readonly CadenaConexion _cadena;
    private readonly OpcionesEnroll _opciones;
    private readonly HttpClient _http;

    public EnrollClient(CadenaConexion cadena, OpcionesEnroll? opciones = null)
    {
        _cadena = cadena;
        _opciones = opciones ?? new OpcionesEnroll();
        var manejador = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            SslOptions = { RemoteCertificateValidationCallback = ValidacionTls.CrearCallback(cadena.Huella) },
        };
        _http = new HttpClient(manejador) { BaseAddress = new Uri(cadena.UrlBase), Timeout = _opciones.TiempoLimitePeticion };
    }

    /// <summary>Comprueba el código sin consumirlo (<c>POST /api/enroll/check</c>). Lanza <see cref="EnrollException"/> si no vale.</summary>
    public async Task ComprobarAsync(CancellationToken ct = default)
    {
        using var _ = await EnviarAsync("/api/enroll/check", new PeticionComprobacion(_cadena.Codigo), ct);
    }

    /// <summary>Canjea el código (<c>POST /api/enroll</c>): lo quema y devuelve el token del detector.</summary>
    public async Task<RespuestaAlta> CanjearAsync(string nombre, string version, IReadOnlyCollection<string>? servicios = null, CancellationToken ct = default)
    {
        using var respuesta = await EnviarAsync("/api/enroll", new PeticionAlta(_cadena.Codigo, nombre, version, servicios), ct);
        RespuestaAlta? alta;
        try
        {
            alta = await respuesta.Content.ReadFromJsonAsync<RespuestaAlta>(ct);
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or NotSupportedException)
        {
            throw new EnrollException(TipoErrorAlta.RespuestaInesperada, "The server answered the enrollment in a format that is not understood.", causa: ex);
        }
        if (alta is null || string.IsNullOrWhiteSpace(alta.Token) || string.IsNullOrWhiteSpace(alta.Name))
        {
            throw new EnrollException(TipoErrorAlta.RespuestaInesperada, "The server accepted the enrollment but did not return a valid token.");
        }
        return alta;
    }

    public void Dispose() => _http.Dispose();

    private async Task<HttpResponseMessage> EnviarAsync<T>(string ruta, T cuerpo, CancellationToken ct)
    {
        for (var intento = 0; ; intento++)
        {
            HttpResponseMessage respuesta;
            try
            {
                respuesta = await _http.PostAsJsonAsync(ruta, cuerpo, ct);
            }
            catch (HttpRequestException ex) when (EsFalloDeCertificado(ex))
            {
                throw new EnrollException(
                    TipoErrorAlta.HuellaNoCoincide,
                    "The server certificate does not match the fingerprint in the connection string. The code was not sent: check that the string belongs to the right server.",
                    causa: ex);
            }
            catch (HttpRequestException ex)
            {
                throw new EnrollException(
                    TipoErrorAlta.SinConexion,
                    $"Could not connect to the server {_cadena.Host}:{_cadena.Puerto}. Check that it is running and that the port is open.",
                    causa: ex);
            }
            catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
            {
                throw new EnrollException(
                    TipoErrorAlta.SinConexion, $"The server {_cadena.Host}:{_cadena.Puerto} did not answer in time.", causa: ex);
            }

            if (respuesta.IsSuccessStatusCode)
            {
                return respuesta;
            }
            using (respuesta)
            {
                if (respuesta.StatusCode != HttpStatusCode.TooManyRequests)
                {
                    throw ErrorDeEstado(respuesta.StatusCode);
                }
                var espera = EsperaPedida(respuesta);
                if (espera > _opciones.MaxEsperaPorReintento || intento >= _opciones.MaxReintentos)
                {
                    throw new EnrollException(
                        TipoErrorAlta.DemasiadosIntentos,
                        $"The server has temporarily blocked enrollment attempts. Try again in {Redondear(espera)}.",
                        espera);
                }
                await _opciones.Esperar(espera, ct);
            }
        }
    }

    private static bool EsFalloDeCertificado(HttpRequestException ex)
    {
        for (var e = ex.InnerException; e is not null; e = e.InnerException)
        {
            if (e is AuthenticationException)
            {
                return true;
            }
        }
        return false;
    }

    private static EnrollException ErrorDeEstado(HttpStatusCode estado) => estado switch
    {
        HttpStatusCode.Unauthorized => new EnrollException(
            TipoErrorAlta.CodigoInvalido,
            "The enrollment code is not valid: it may not exist, may have expired or may already be used (single-use code). Check the shared enrollment key (the one from the central server installer, -ClaveAlta) or ask the server administrator for a new string."),
        HttpStatusCode.Conflict => new EnrollException(
            TipoErrorAlta.NombreEnUso,
            "A detector with that name already exists on the server. Pick another name, or ask for a new code to replace it."),
        _ => new EnrollException(TipoErrorAlta.RespuestaInesperada, $"The server answered with an unexpected status ({(int)estado})."),
    };

    private TimeSpan EsperaPedida(HttpResponseMessage respuesta)
    {
        var ra = respuesta.Headers.RetryAfter;
        var espera = ra?.Delta ?? (ra?.Date is { } fecha ? fecha - _opciones.Reloj.GetUtcNow() : _opciones.EsperaPorDefecto);
        return espera < TimeSpan.Zero ? TimeSpan.Zero : espera;
    }

    private static string Redondear(TimeSpan t) =>
        t.TotalMinutes >= 1 ? $"{Math.Ceiling(t.TotalMinutes):0} min" : $"{Math.Ceiling(t.TotalSeconds):0} s";
}
