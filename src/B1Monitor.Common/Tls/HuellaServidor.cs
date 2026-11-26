using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;

namespace B1Monitor.Common.Tls;

/// <summary>
/// Confianza en el primer uso (TOFU) para el instalador del detector: lee la huella SHA-256 del certificado que presenta el
/// servidor central para fijarla después (pinning). Solo hace el apretón TLS y cierra: no envía ni un byte de datos, así que
/// ningún secreto (clave de alta, token) viaja hacia un servidor sin verificar. Quien instale debe estar seguro de que la
/// dirección es la del servidor central; una vez fijada la huella, todo lo demás se valida contra ella.
/// </summary>
public static class HuellaServidor
{
    public static async Task<string> ObtenerAsync(string host, int puerto, CancellationToken ct = default)
    {
        using var limite = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limite.CancelAfter(TimeSpan.FromSeconds(15));
        string? huella = null;
        using var tcp = new TcpClient();
        try
        {
            await tcp.ConnectAsync(host, puerto, limite.Token).ConfigureAwait(false);
            using var ssl = new SslStream(tcp.GetStream(), false, (_, certificado, _, _) =>
            {
                huella = certificado is null ? null : ValidacionTls.Huella(certificado);   // se calcula aquí: el certificado se libera con la conexión
                return true;                    // solo para leer la huella; no se envía nada por este canal
            });
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host }, limite.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is SocketException or IOException or System.Security.Authentication.AuthenticationException or OperationCanceledException)
        {
            throw new InvalidOperationException(
                $"Could not connect over HTTPS to {host}:{puerto} to read its certificate ({(e is OperationCanceledException ? "no answer in time" : e.Message)}). " +
                "Check the address, that the central server is running and that the port is open.", e);
        }
        return huella ?? throw new InvalidOperationException($"The server {host}:{puerto} presented no certificate.");
    }
}
