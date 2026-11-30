using System.Security.Cryptography.X509Certificates;
using B1Monitor.Backend.Core.Tls;
using B1Monitor.Common.Sistema;
using B1Monitor.Common.Tls;
using B1Monitor.Common.Validacion;

namespace B1Monitor.Backend.Core.Comandos;

/// <summary>Lo que <c>install-service</c> y <c>status</c> preguntan al servicio ya arrancado por HTTPS, con la huella esperada fijada.</summary>
public interface IApiBackend
{
    /// <summary><c>GET /api/version</c> con pinning de <paramref name="huellaEsperada"/>; null si no responde, el certificado no coincide o la respuesta no es la esperada.</summary>
    Task<RespuestaVersion?> VersionAsync(int puerto, string huellaEsperada, CancellationToken ct);

    /// <summary>Detectores registrados (<c>GET /api/detectors</c>): (total, con envío reciente); null si no responde.</summary>
    Task<(int Total, int Activos)?> DetectoresAsync(int puerto, string huellaEsperada, CancellationToken ct);
}

public sealed record RespuestaVersion(string Version, string Huella);

/// <summary>El certificado del backend visto desde los subcomandos (la implementación real envuelve <see cref="CertService"/>).</summary>
public interface ICertificadosBackend
{
    EstadoCertificado Estado(string dirTls);

    /// <summary>Reutiliza el autofirmado válido que haya o genera uno (con <paramref name="renovar"/>, siempre uno nuevo). Devuelve (huella, caducidad).</summary>
    (string Huella, DateTimeOffset Caduca) Autofirmado(string dirTls, IEnumerable<string> nombres, IEnumerable<string> ips, string? cuenta, bool renovar);

    /// <summary>Importa un .pfx propio (comprobándolo antes). Lanza <see cref="CertificadoException"/> con un mensaje claro.</summary>
    (string Huella, DateTimeOffset Caduca) ImportarPfx(string rutaPfx, string contrasena, string dirTls, string? cuenta);

    /// <summary>Comprueba un .pfx sin guardar nada y devuelve su huella.</summary>
    string ComprobarPfx(string rutaPfx, string contrasena);
}

public sealed class CertificadosBackendReal(CertService servicio) : ICertificadosBackend
{
    public EstadoCertificado Estado(string dirTls) => servicio.Estado(dirTls);

    public (string Huella, DateTimeOffset Caduca) Autofirmado(string dirTls, IEnumerable<string> nombres, IEnumerable<string> ips, string? cuenta, bool renovar)
    {
        using var cert = renovar
            ? servicio.GenerarAutofirmado(dirTls, nombres, ips, cuenta)
            : servicio.AsegurarCertificado(dirTls, nombres, ips, cuenta);
        return (CertService.Huella(cert), new DateTimeOffset(cert.NotAfter.ToUniversalTime()));
    }

    public (string Huella, DateTimeOffset Caduca) ImportarPfx(string rutaPfx, string contrasena, string dirTls, string? cuenta)
    {
        using X509Certificate2 cert = servicio.ImportarPfx(rutaPfx, contrasena, dirTls, cuenta);
        return (CertService.Huella(cert), new DateTimeOffset(cert.NotAfter.ToUniversalTime()));
    }

    public string ComprobarPfx(string rutaPfx, string contrasena) => servicio.ComprobarPfx(rutaPfx, contrasena);
}

/// <summary>Todo lo que los subcomandos del backend necesitan del sistema, inyectable: en producción son las versiones reales, en las pruebas dobles.</summary>
public sealed class EntornoBackend
{
    public required IFileSystem Fs { get; init; }

    public required IServiceManager Servicios { get; init; }

    public required IPerfilServicio Perfiles { get; init; }

    public required IConsole Consola { get; init; }

    public required IPortProbe Sonda { get; init; }

    public required IApiBackend Api { get; init; }

    public required ICertificadosBackend Certificados { get; init; }

    /// <summary>Versión de este ejecutable.</summary>
    public required string Version { get; init; }

    /// <summary>Ruta del exe que se está ejecutando (para medir su tamaño en <c>validar</c>).</summary>
    public required string RutaExeActual { get; init; }

    /// <summary>De dónde se lee la contraseña del .pfx (<c>--pfx-stdin</c>): una línea de la entrada estándar.</summary>
    public Func<string?> LeerEntrada { get; init; } = () => Console.In.ReadLine()?.TrimStart((char)0xFEFF);   // PowerShell 5.1 puede anteponer un BOM UTF-8 a la entrada

    /// <summary>Comprobaciones de <c>/api/version</c> tras arrancar el servicio y la espera entre ellas.</summary>
    public int IntentosSalud { get; init; } = 30;

    public TimeSpan EsperaSalud { get; init; } = TimeSpan.FromSeconds(1);

    public Func<TimeSpan, CancellationToken, Task> Esperar { get; init; } = Task.Delay;
}

/// <summary>Cliente HTTPS real hacia el propio servicio (127.0.0.1), con la huella del certificado fijada.</summary>
public sealed class ApiBackendHttp : IApiBackend
{
    public async Task<RespuestaVersion?> VersionAsync(int puerto, string huellaEsperada, CancellationToken ct)
    {
        try
        {
            using var http = Crear(puerto, huellaEsperada);
            using var respuesta = await http.GetAsync("/api/version", ct).ConfigureAwait(false);
            if (!respuesta.IsSuccessStatusCode)
            {
                return null;
            }
            using var doc = System.Text.Json.JsonDocument.Parse(await respuesta.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            var raiz = doc.RootElement;
            if (raiz.ValueKind != System.Text.Json.JsonValueKind.Object || !raiz.TryGetProperty("version", out var v)
                || !raiz.TryGetProperty("tls", out var tls) || !tls.TryGetProperty("fingerprint_sha256", out var fp))
            {
                return null;
            }
            return new RespuestaVersion(v.ToString(), fp.ToString());
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    public async Task<(int Total, int Activos)?> DetectoresAsync(int puerto, string huellaEsperada, CancellationToken ct)
    {
        try
        {
            using var http = Crear(puerto, huellaEsperada);
            using var respuesta = await http.GetAsync("/api/detectors", ct).ConfigureAwait(false);
            if (!respuesta.IsSuccessStatusCode)
            {
                return null;
            }
            using var doc = System.Text.Json.JsonDocument.Parse(await respuesta.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            var lista = doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array ? doc.RootElement
                : doc.RootElement.TryGetProperty("detectors", out var d) ? d : default;
            if (lista.ValueKind != System.Text.Json.JsonValueKind.Array)
            {
                return null;
            }
            var total = 0;
            var activos = 0;
            foreach (var e in lista.EnumerateArray())
            {
                total++;
                if (e.ValueKind == System.Text.Json.JsonValueKind.Object && e.TryGetProperty("up", out var up) && up.ValueKind == System.Text.Json.JsonValueKind.True)
                {
                    activos++;
                }
            }
            return (total, activos);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static HttpClient Crear(int puerto, string huella)
    {
        var manejador = new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false };
        manejador.SslOptions.RemoteCertificateValidationCallback = ValidacionTls.CrearCallback(huella);
        return new HttpClient(manejador) { BaseAddress = new Uri($"https://127.0.0.1:{puerto}"), Timeout = TimeSpan.FromSeconds(10) };
    }
}
