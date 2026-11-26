using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace B1Monitor.Detector.Tests.Support;

/// <summary>Certificados autofirmados de usar y tirar para las pruebas de TLS (ECDSA P-256, válidos para 127.0.0.1 y localhost).</summary>
public static class CertificadosPrueba
{
    public static X509Certificate2 Autofirmado(string nombre = "prueba-b1monitor")
    {
        using var clave = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest("CN=" + nombre, clave, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        san.AddDnsName("localhost");
        req.CertificateExtensions.Add(san.Build());
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));
        using var temporal = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(2));
        // Kestrel/SChannel necesita la clave persistida: se pasa por PKCS#12 en memoria
        return X509CertificateLoader.LoadPkcs12(temporal.Export(X509ContentType.Pfx, "t"), "t", X509KeyStorageFlags.Exportable);
    }
}
