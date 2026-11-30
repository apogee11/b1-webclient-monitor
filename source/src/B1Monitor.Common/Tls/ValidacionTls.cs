using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace B1Monitor.Common.Tls;

/// <summary>
/// Validación del certificado del backend (ADR 0005): por huella SHA-256 (pinning), contra una CA propia
/// (<c>ca_cert</c>) o con el almacén de Windows. Nunca se degrada a «aceptar todo».
/// </summary>
public static class ValidacionTls
{
    /// <summary>Huella SHA-256 del certificado, en minúsculas y sin separadores (64 caracteres hex).</summary>
    public static string Huella(X509Certificate certificado) =>
        Convert.ToHexString(SHA256.HashData(certificado.GetRawCertData())).ToLowerInvariant();

    /// <summary>Normaliza una huella escrita por una persona: minúsculas, sin «:», espacios ni guiones. Null si no son 64 hex.</summary>
    public static string? NormalizarHuella(string? texto)
    {
        if (string.IsNullOrWhiteSpace(texto))
        {
            return null;
        }
        var limpio = new string(texto.Where(c => c is not (':' or ' ' or '-' or '\t')).ToArray()).ToLowerInvariant();
        return limpio.Length == 64 && limpio.All(Uri.IsHexDigit) ? limpio : null;
    }

    /// <summary>
    /// Crea el callback de validación. Con <paramref name="huellaFijada"/> solo se acepta ese certificado exacto (aunque
    /// la cadena no valide). Con <paramref name="rutaCa"/> se valida la cadena contra esa CA y el nombre. Sin ninguno,
    /// se usa el almacén del sistema (sin errores de política).
    /// </summary>
    public static RemoteCertificateValidationCallback CrearCallback(string? huellaFijada, string? rutaCa = null)
    {
        var fijada = NormalizarHuella(huellaFijada);
        if (!string.IsNullOrWhiteSpace(huellaFijada) && fijada is null)
        {
            throw new ArgumentException("The SHA-256 fingerprint must be 64 hexadecimal characters.", nameof(huellaFijada));
        }
        X509Certificate2Collection? cas = null;
        if (!string.IsNullOrWhiteSpace(rutaCa))
        {
            cas = new X509Certificate2Collection();
            // un fichero PEM puede traer varias CAs (como cafile de Python); si no es PEM se carga como un único certificado
            try
            {
                cas.ImportFromPemFile(rutaCa);
            }
            catch (CryptographicException)
            {
                cas.Add(X509CertificateLoader.LoadCertificateFromFile(rutaCa));
            }
            if (cas.Count == 0)
            {
                cas.Add(X509CertificateLoader.LoadCertificateFromFile(rutaCa));
            }
        }

        return (_, certificado, cadena, errores) =>
        {
            if (certificado is null)
            {
                return false;
            }
            if (fijada is not null)
            {
                return CryptographicOperations.FixedTimeEquals(
                    System.Text.Encoding.ASCII.GetBytes(Huella(certificado)), System.Text.Encoding.ASCII.GetBytes(fijada));
            }
            if (cas is not null)
            {
                if ((errores & SslPolicyErrors.RemoteCertificateNameMismatch) != 0)
                {
                    return false;
                }
                using var propia = new X509Chain();
                propia.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                propia.ChainPolicy.CustomTrustStore.AddRange(cas);
                propia.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                propia.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1"));      // serverAuth, como Purpose.SERVER_AUTH
                if (cadena is not null)
                {
                    foreach (var e in cadena.ChainElements)
                    {
                        propia.ChainPolicy.ExtraStore.Add(e.Certificate);          // intermedios que manda el servidor
                    }
                }
                using var hoja = new X509Certificate2(certificado);
                return propia.Build(hoja);
            }
            return errores == SslPolicyErrors.None;
        };
    }
}
