using System.Net;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;
using B1Monitor.Common.Sistema;
using B1Monitor.Common.Sistema.Reales;
using B1Monitor.Common.Tls;

namespace B1Monitor.Backend.Core.Tls;

/// <summary>Error de certificado con un mensaje pensado para mostrarse tal cual a quien administra el backend.</summary>
public sealed class CertificadoException(string mensaje) : Exception(mensaje);

/// <summary>Estado público del certificado del backend. No contiene secretos.</summary>
public sealed record EstadoCertificado(bool Existe, DateTimeOffset? NotAfter, string? Huella);

/// <summary>
/// Certificado TLS propio del backend (ADR 0005). Guarda <c>servidor.pfx</c> y <c>servidor.pfx.pwd</c> en la carpeta TLS;
/// la contraseña del pfx es aleatoria (autofirmado) o la del pfx importado y se guarda protegida con DPAPI (ámbito
/// máquina). La carpeta solo es accesible a SYSTEM, Administradores y, si se indica, la cuenta del servicio.
/// </summary>
public sealed class CertService(IFileSystem? fs = null, Func<DateTimeOffset>? reloj = null)
{
    public const string NombrePfx = "servidor.pfx";
    public const string NombrePwd = "servidor.pfx.pwd";
    public const int AniosValidez = 5;

    private static readonly byte[] Entropia = "SeidorB1Monitor.tls.v1"u8.ToArray();
    private static readonly Oid ServerAuth = new("1.3.6.1.5.5.7.3.1");

    private readonly IFileSystem _fs = fs ?? new FileSystemReal();
    private readonly Func<DateTimeOffset> _reloj = reloj ?? (() => DateTimeOffset.UtcNow);

    public static string RutaPfx(string dirTls) => Path.Combine(dirTls, NombrePfx);

    public static string RutaPwd(string dirTls) => Path.Combine(dirTls, NombrePwd);

    /// <summary>Huella SHA-256 del certificado (hex minúsculas, 64 caracteres).</summary>
    public static string Huella(X509Certificate2 certificado) => ValidacionTls.Huella(certificado);

    /// <summary>
    /// Genera un autofirmado ECDSA P-256 / SHA-256 de 5 años con SAN (equipo, FQDN, localhost, loopback y lo indicado) y
    /// lo guarda en <paramref name="dirTls"/>, sustituyendo el que hubiera. Devuelve el certificado (sin clave privada).
    /// </summary>
    public X509Certificate2 GenerarAutofirmado(string dirTls, IEnumerable<string>? nombres = null,
        IEnumerable<string>? ips = null, string? cuentaServicio = null)
    {
        var equipo = Environment.MachineName;
        var san = new SubjectAlternativeNameBuilder();
        var dnsVistos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ipsVistas = new HashSet<IPAddress>();

        void AnadirDns(string? nombre)
        {
            if (!string.IsNullOrWhiteSpace(nombre) && dnsVistos.Add(nombre.Trim()))
            {
                san.AddDnsName(nombre.Trim());
            }
        }

        void AnadirIp(IPAddress ip)
        {
            if (ipsVistas.Add(ip))
            {
                san.AddIpAddress(ip);
            }
        }

        AnadirDns(equipo);
        AnadirDns(NombreCompleto(equipo));
        AnadirDns("localhost");
        AnadirIp(IPAddress.Loopback);
        AnadirIp(IPAddress.IPv6Loopback);
        foreach (var nombre in nombres ?? [])
        {
            AnadirDns(nombre);
        }
        foreach (var texto in ips ?? [])
        {
            if (!IPAddress.TryParse(texto?.Trim(), out var ip))
            {
                throw new CertificadoException($"The IP address '{texto}' is not valid.");
            }
            AnadirIp(ip);
        }

        using var clave = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var peticion = new CertificateRequest($"CN={equipo}", clave, HashAlgorithmName.SHA256);
        peticion.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        peticion.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        peticion.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([ServerAuth], false));
        peticion.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(peticion.PublicKey, false));
        peticion.CertificateExtensions.Add(san.Build());

        var ahora = _reloj();
        using var conClave = peticion.CreateSelfSigned(ahora.AddMinutes(-10), ahora.AddYears(AniosValidez));

        var contrasena = ContrasenaAleatoria();
        var pfx = conClave.ExportPkcs12(new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 100_000), contrasena);
        Guardar(dirTls, pfx, contrasena, cuentaServicio);
        return X509CertificateLoader.LoadCertificate(conClave.RawData);
    }

    /// <summary>
    /// Importa un <c>.pfx</c> propio: comprueba contraseña, clave privada, vigencia y uso para servidor TLS; lo copia a
    /// <paramref name="dirTls"/> y guarda la contraseña con DPAPI. Lanza <see cref="CertificadoException"/> con un mensaje claro.
    /// </summary>
    public X509Certificate2 ImportarPfx(string rutaPfx, string contrasena, string dirTls, string? cuentaServicio = null)
    {
        var (bytes, publico) = LeerYComprobarPfx(rutaPfx, contrasena);
        Guardar(dirTls, bytes, contrasena, cuentaServicio);
        return publico;
    }

    /// <summary>Comprueba un <c>.pfx</c> (existe, contraseña, clave privada, vigencia y uso de servidor) sin guardar nada. Devuelve su huella SHA-256.</summary>
    public string ComprobarPfx(string rutaPfx, string contrasena)
    {
        var (_, publico) = LeerYComprobarPfx(rutaPfx, contrasena);
        using (publico)
        {
            return Huella(publico);
        }
    }

    private (byte[] Bytes, X509Certificate2 Publico) LeerYComprobarPfx(string rutaPfx, string contrasena)
    {
        if (!_fs.ExisteFichero(rutaPfx))
        {
            throw new CertificadoException($"File '{rutaPfx}' does not exist.");
        }
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(rutaPfx);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new CertificadoException($"Cannot read '{rutaPfx}': {e.Message}");
        }

        using var cert = AbrirPfx(bytes, contrasena, X509KeyStorageFlags.EphemeralKeySet);
        if (!cert.HasPrivateKey)
        {
            throw new CertificadoException("The .pfx does not contain the certificate private key.");
        }
        ValidarVigencia(cert);
        ValidarUsoServidor(cert);
        return (bytes, X509CertificateLoader.LoadCertificate(cert.RawData));
    }

    /// <summary>
    /// Carga el certificado guardado, listo para Kestrel. Se usa <c>MachineKeySet</c>: SChannel (que usa Kestrel) no
    /// puede utilizar claves <c>EphemeralKeySet</c> (el handshake falla, comprobado en esta máquina) y una cuenta de
    /// servicio virtual no tiene perfil de usuario, así que la clave se materializa en el almacén de la máquina.
    /// </summary>
    public X509Certificate2 Cargar(string dirTls)
    {
        var rutaPfx = RutaPfx(dirTls);
        if (!_fs.ExisteFichero(rutaPfx) || !_fs.ExisteFichero(RutaPwd(dirTls)))
        {
            throw new CertificadoException($"No certificate in '{dirTls}'. Generate one or import a .pfx.");
        }
        var contrasena = LeerContrasena(dirTls);
        var bytes = File.ReadAllBytes(rutaPfx);
        X509Certificate2 cert;
        try
        {
            cert = AbrirPfx(bytes, contrasena, X509KeyStorageFlags.MachineKeySet);
        }
        catch (CertificadoException e) when (e.Message.Contains("0x80090010", StringComparison.Ordinal))
        {
            // una cuenta sin privilegios (la cuenta virtual del servicio) no puede crear claves en el almacén de la máquina
            cert = AbrirPfx(bytes, contrasena, X509KeyStorageFlags.UserKeySet);
        }
        if (!cert.HasPrivateKey)
        {
            cert.Dispose();
            throw new CertificadoException("The stored certificate has no private key.");
        }
        return cert;
    }

    /// <summary>Estado del certificado guardado (existe, caducidad y huella) sin exponer secretos.</summary>
    public EstadoCertificado Estado(string dirTls)
    {
        if (!_fs.ExisteFichero(RutaPfx(dirTls)) || !_fs.ExisteFichero(RutaPwd(dirTls)))
        {
            return new EstadoCertificado(false, null, null);
        }
        try
        {
            using var cert = Cargar(dirTls);
            return new EstadoCertificado(true, new DateTimeOffset(cert.NotAfter.ToUniversalTime()), Huella(cert));
        }
        catch (Exception e) when (e is CertificadoException or CryptographicException)
        {
            return new EstadoCertificado(false, null, null);
        }
    }

    /// <summary>
    /// Idempotente: si hay un certificado válido (se abre, tiene clave y no ha caducado) lo reutiliza y su huella no
    /// cambia al reiniciar; si falta, está dañado o caducó, genera un autofirmado nuevo (otra huella).
    /// </summary>
    public X509Certificate2 AsegurarCertificado(string dirTls, IEnumerable<string>? nombres = null,
        IEnumerable<string>? ips = null, string? cuentaServicio = null)
    {
        string? motivo = null;
        try
        {
            var cert = Cargar(dirTls);
            if (_reloj() < new DateTimeOffset(cert.NotAfter.ToUniversalTime()))
            {
                return cert;
            }
            cert.Dispose();
        }
        catch (Exception e) when (e is CertificadoException or CryptographicException or IOException or UnauthorizedAccessException)
        {
            // falta o está dañado: se genera uno nuevo (y si no se puede, el error dice por qué no se pudo cargar el que había)
            motivo = e.Message;
        }
        try
        {
            GenerarAutofirmado(dirTls, nombres, ips, cuentaServicio).Dispose();
        }
        catch (UnauthorizedAccessException e) when (motivo is not null)
        {
            throw new CertificadoException($"Could not load the certificate from '{dirTls}' ({motivo}) and this account cannot generate another ({e.Message}).");
        }
        return Cargar(dirTls);
    }

    private string LeerContrasena(string dirTls)
    {
        try
        {
            var protegida = Convert.FromBase64String(_fs.LeerTexto(RutaPwd(dirTls)).Trim());
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(protegida, Entropia, DataProtectionScope.LocalMachine));
        }
        catch (Exception e) when (e is FormatException or CryptographicException)
        {
            throw new CertificadoException("Cannot read the protected certificate password (was it copied from another machine?). Generate or import it again.");
        }
    }

    private void Guardar(string dirTls, byte[] pfx, string contrasena, string? cuentaServicio)
    {
        PrepararCarpeta(dirTls, cuentaServicio);
        var protegida = ProtectedData.Protect(Encoding.UTF8.GetBytes(contrasena), Entropia, DataProtectionScope.LocalMachine);
        File.WriteAllBytes(RutaPfx(dirTls), pfx);
        _fs.EscribirTexto(RutaPwd(dirTls), Convert.ToBase64String(protegida));
    }

    /// <summary>Crea la carpeta y deja solo SYSTEM, Administradores y (opcional) la cuenta del servicio, con herencia cortada.</summary>
    private void PrepararCarpeta(string dirTls, string? cuentaServicio)
    {
        _fs.CrearDirectorio(dirTls);
        _fs.RestringirAcceso(dirTls);
        if (string.IsNullOrWhiteSpace(cuentaServicio))
        {
            return;
        }
        SecurityIdentifier sid;
        try
        {
            sid = (SecurityIdentifier)new NTAccount(cuentaServicio.Trim()).Translate(typeof(SecurityIdentifier));
        }
        catch (IdentityNotMappedException)
        {
            throw new CertificadoException($"The service account '{cuentaServicio}' does not exist on this machine.");
        }
        var info = new DirectoryInfo(dirTls);
        var seguridad = info.GetAccessControl();
        seguridad.AddAccessRule(new FileSystemAccessRule(
            sid, FileSystemRights.ReadAndExecute, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None, AccessControlType.Allow));
        info.SetAccessControl(seguridad);
    }

    private static X509Certificate2 AbrirPfx(byte[] bytes, string contrasena, X509KeyStorageFlags flags)
    {
        try
        {
            return X509CertificateLoader.LoadPkcs12(bytes, contrasena, flags);
        }
        catch (CryptographicException e)
        {
            throw new CertificadoException(e.Message.Contains("password", StringComparison.OrdinalIgnoreCase)
                || e.HResult is unchecked((int)0x80070056)
                    ? "The .pfx password is incorrect."
                    : $"The file is not a valid .pfx or is damaged (or the password is wrong, or the account cannot use the key store): {e.Message} (0x{e.HResult:X8}).");
        }
    }

    private void ValidarVigencia(X509Certificate2 cert)
    {
        var ahora = _reloj();
        if (ahora >= new DateTimeOffset(cert.NotAfter.ToUniversalTime()))
        {
            throw new CertificadoException($"The certificate expired on {cert.NotAfter.ToUniversalTime():yyyy-MM-dd}.");
        }
        if (ahora < new DateTimeOffset(cert.NotBefore.ToUniversalTime()))
        {
            throw new CertificadoException($"The certificate is not valid yet (from {cert.NotBefore.ToUniversalTime():yyyy-MM-dd}).");
        }
    }

    private static void ValidarUsoServidor(X509Certificate2 cert)
    {
        var eku = cert.Extensions.OfType<X509EnhancedKeyUsageExtension>().FirstOrDefault();
        if (eku is not null && !eku.EnhancedKeyUsages.Cast<Oid>().Any(o => o.Value == ServerAuth.Value))
        {
            throw new CertificadoException("The certificate cannot authenticate a TLS server (the 'serverAuth' usage is missing).");
        }
        var uso = cert.Extensions.OfType<X509KeyUsageExtension>().FirstOrDefault();
        if (uso is not null && (uso.KeyUsages & (X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment | X509KeyUsageFlags.KeyAgreement)) == 0)
        {
            throw new CertificadoException("The certificate key usage does not allow server TLS.");
        }
    }

    private static string ContrasenaAleatoria() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    private static string NombreCompleto(string equipo)
    {
        try
        {
            return Dns.GetHostEntry(equipo).HostName;
        }
        catch (Exception e) when (e is SocketException or ArgumentException)
        {
            return equipo;
        }
    }
}
