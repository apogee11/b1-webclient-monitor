using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;

namespace B1Monitor.Backend.Core.Tls;

public static class KestrelTls
{
    /// <summary>
    /// Escucha por HTTPS en <paramref name="host"/>:<paramref name="puerto"/> (host vacío, «*» o «+» = todas las
    /// interfaces; «localhost» = loopback IPv4) con TLS 1.2 y 1.3, HTTP/1.1 y HTTP/2, sin certificado de cliente.
    /// </summary>
    public static void ConfigurarHttps(this KestrelServerOptions opciones, string host, int puerto, X509Certificate2 certificado)
    {
        var direccion = host.Trim() switch
        {
            "" or "*" or "+" or "0.0.0.0" => IPAddress.Any,
            "localhost" => IPAddress.Loopback,
            var h when IPAddress.TryParse(h, out var ip) => ip,
            var h => throw new ArgumentException($"The listen host '{h}' is not an IP, 'localhost' or '*'.", nameof(host)),
        };
        opciones.Listen(direccion, puerto, escucha =>
        {
            escucha.Protocols = HttpProtocols.Http1AndHttp2;
            escucha.UseHttps(https =>
            {
                https.ServerCertificate = certificado;
                https.SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;
                https.ClientCertificateMode = ClientCertificateMode.NoCertificate;
            });
        });
    }
}
