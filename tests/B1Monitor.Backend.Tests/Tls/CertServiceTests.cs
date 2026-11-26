using System.Net;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using B1Monitor.Backend.Core.Tls;

namespace B1Monitor.Backend.Tests.Tls;

public class CertServiceTests
{
    private static List<string> Sans(X509Certificate2 cert)
    {
        var ext = cert.Extensions.OfType<X509SubjectAlternativeNameExtension>().Single();
        return ext.EnumerateDnsNames().Select(d => "dns:" + d.ToLowerInvariant())
            .Concat(ext.EnumerateIPAddresses().Select(i => "ip:" + i)).ToList();
    }

    [Fact]
    public void GeneraAutofirmadoConSanCurvaVigenciaYUsos()
    {
        using var dir = new CarpetaTemporal();
        var svc = new CertService();
        using var cert = svc.GenerarAutofirmado(dir.Tls, ["backend.cliente.local"], ["10.20.30.40"]);

        var sans = Sans(cert);
        Assert.Contains("dns:" + Environment.MachineName.ToLowerInvariant(), sans);
        Assert.Contains("dns:localhost", sans);
        Assert.Contains("dns:backend.cliente.local", sans);
        Assert.Contains("ip:127.0.0.1", sans);
        Assert.Contains("ip:::1", sans);
        Assert.Contains("ip:10.20.30.40", sans);
        Assert.Equal("CN=" + Environment.MachineName, cert.Subject);

        using var clave = cert.GetECDsaPublicKey()!;
        Assert.Equal("nistP256", clave.ExportParameters(false).Curve.Oid.FriendlyName);
        Assert.Contains("sha256", cert.SignatureAlgorithm.FriendlyName!, StringComparison.OrdinalIgnoreCase);

        var dias = (cert.NotAfter - cert.NotBefore).TotalDays;
        Assert.InRange(dias, 5 * 365, 5 * 366 + 1);
        Assert.True(cert.NotBefore.ToUniversalTime() < DateTime.UtcNow);

        Assert.False(cert.Extensions.OfType<X509BasicConstraintsExtension>().Single().CertificateAuthority);
        Assert.Equal(X509KeyUsageFlags.DigitalSignature, cert.Extensions.OfType<X509KeyUsageExtension>().Single().KeyUsages);
        Assert.Equal("1.3.6.1.5.5.7.3.1",
            cert.Extensions.OfType<X509EnhancedKeyUsageExtension>().Single().EnhancedKeyUsages.Cast<Oid>().Single().Value);
        Assert.False(cert.HasPrivateKey);
    }

    [Fact]
    public void LaHuellaEsEstableTrasCargarYTieneFormato()
    {
        using var dir = new CarpetaTemporal();
        var svc = new CertService();
        using var generado = svc.GenerarAutofirmado(dir.Tls);
        using var cargado = svc.Cargar(dir.Tls);

        var huella = CertService.Huella(cargado);
        Assert.Equal(CertService.Huella(generado), huella);
        Assert.Matches("^[0-9a-f]{64}$", huella);
        Assert.True(cargado.HasPrivateKey);
        var estado = svc.Estado(dir.Tls);
        Assert.True(estado.Existe);
        Assert.Equal(huella, estado.Huella);
        Assert.False(svc.Estado(Path.Combine(dir.Ruta, "no-existe")).Existe);
    }

    [Fact]
    public void LaContrasenaSeGuardaProtegidaYNoEnClaro()
    {
        using var dir = new CarpetaTemporal();
        var svc = new CertService();
        svc.GenerarAutofirmado(dir.Tls).Dispose();

        var guardado = File.ReadAllText(CertService.RutaPwd(dir.Tls)).Trim();
        var protegida = Convert.FromBase64String(guardado);
        var claro = ProtectedData.Unprotect(protegida, "SeidorB1Monitor.tls.v1"u8.ToArray(), DataProtectionScope.LocalMachine);
        var contrasena = System.Text.Encoding.UTF8.GetString(claro);

        Assert.True(contrasena.Length >= 40);
        Assert.DoesNotContain(contrasena, guardado);
        Assert.DoesNotContain(contrasena, File.ReadAllText(CertService.RutaPwd(dir.Tls)));
        // el pfx solo abre con esa contraseña y no con una vacía
        var pfx = File.ReadAllBytes(CertService.RutaPfx(dir.Tls));
        Assert.Throws<CryptographicException>(() => X509CertificateLoader.LoadPkcs12(pfx, "", X509KeyStorageFlags.EphemeralKeySet));
        using var ok = X509CertificateLoader.LoadPkcs12(pfx, contrasena, X509KeyStorageFlags.EphemeralKeySet);
        Assert.True(ok.HasPrivateKey);
    }

    [Fact]
    public void LaCarpetaTlsTieneAclMinimaSinHerencia()
    {
        using var dir = new CarpetaTemporal();
        new CertService().GenerarAutofirmado(dir.Tls).Dispose();

        var reglas = new DirectoryInfo(dir.Tls).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>().ToList();
        Assert.All(reglas, r => Assert.False(r.IsInherited));
        var sids = reglas.Select(r => ((SecurityIdentifier)r.IdentityReference).Value).Distinct().Order().ToList();
        Assert.Equal(new[] { "S-1-5-18", "S-1-5-32-544" }, sids);
    }

    [Fact]
    public void ConCuentaDeServicioSeAnadeSoloLecturaParaEsaCuenta()
    {
        using var dir = new CarpetaTemporal();
        using var cert = new CertService().GenerarAutofirmado(dir.Tls, cuentaServicio: "NT AUTHORITY\\LOCAL SERVICE");

        var reglas = new DirectoryInfo(dir.Tls).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>().ToList();
        var servicio = Assert.Single(reglas, r => ((SecurityIdentifier)r.IdentityReference).Value == "S-1-5-19");
        Assert.False((servicio.FileSystemRights & FileSystemRights.Write) != 0);
        Assert.Equal(3, reglas.Select(r => r.IdentityReference).Distinct().Count());
    }

    [Fact]
    public void UnaCuentaInexistenteDaUnErrorClaro()
    {
        using var dir = new CarpetaTemporal();
        var e = Assert.Throws<CertificadoException>(() =>
            new CertService().GenerarAutofirmado(dir.Tls, cuentaServicio: "NT SERVICE\\NoExisteB1M" + Guid.NewGuid().ToString("N")[..6]));
        Assert.Contains("does not exist", e.Message);
    }

    [Fact]
    public void UnaIpInvalidaSeRechaza()
    {
        using var dir = new CarpetaTemporal();
        Assert.Throws<CertificadoException>(() => new CertService().GenerarAutofirmado(dir.Tls, ips: ["no-es-ip"]));
    }

    [Fact]
    public void AsegurarCertificadoEsIdempotenteYRegeneraSiCaduca()
    {
        using var dir = new CarpetaTemporal();
        var svc = new CertService();
        using var uno = svc.AsegurarCertificado(dir.Tls);
        using var dos = svc.AsegurarCertificado(dir.Tls);
        Assert.Equal(CertService.Huella(uno), CertService.Huella(dos));

        // dentro de 6 años el certificado habrá caducado: se genera otro distinto
        var futuro = new CertService(reloj: () => DateTimeOffset.UtcNow.AddYears(6));
        using var tres = futuro.AsegurarCertificado(dir.Tls);
        Assert.NotEqual(CertService.Huella(uno), CertService.Huella(tres));
    }

    [Fact]
    public void AsegurarCertificadoRegeneraSiElPfxEstaDanado()
    {
        using var dir = new CarpetaTemporal();
        var svc = new CertService();
        using var uno = svc.AsegurarCertificado(dir.Tls);
        File.WriteAllBytes(CertService.RutaPfx(dir.Tls), [1, 2, 3]);
        using var dos = svc.AsegurarCertificado(dir.Tls);
        Assert.NotEqual(CertService.Huella(uno), CertService.Huella(dos));
    }

    [Fact]
    public void CargarSinCertificadoDaUnErrorClaro()
    {
        using var dir = new CarpetaTemporal();
        var e = Assert.Throws<CertificadoException>(() => new CertService().Cargar(dir.Tls));
        Assert.Contains("No certificate", e.Message);
    }

    private static string PfxPropio(string carpeta, string contrasena, bool conClave = true, bool serverAuth = true,
        DateTimeOffset? hasta = null)
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest("CN=propio", ecdsa, HashAlgorithmName.SHA256);
        if (serverAuth)
        {
            req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        }
        else
        {
            req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.2")], false));
        }
        var ahora = DateTimeOffset.UtcNow;
        using var cert = req.CreateSelfSigned(ahora.AddYears(-3), hasta ?? ahora.AddYears(1));
        var ruta = Path.Combine(carpeta, Guid.NewGuid().ToString("N")[..6] + ".pfx");
        Directory.CreateDirectory(carpeta);
        File.WriteAllBytes(ruta, conClave ? cert.Export(X509ContentType.Pfx, contrasena) : X509CertificateLoader.LoadCertificate(cert.RawData).Export(X509ContentType.Pfx, contrasena));
        return ruta;
    }

    [Fact]
    public void ImportaUnPfxValidoYGuardaLaContrasenaConDpapi()
    {
        using var dir = new CarpetaTemporal();
        var origen = PfxPropio(dir.Ruta, "Contra-Secreta-123");
        var svc = new CertService();
        using var importado = svc.ImportarPfx(origen, "Contra-Secreta-123", dir.Tls);
        using var cargado = svc.Cargar(dir.Tls);

        Assert.Equal(CertService.Huella(importado), CertService.Huella(cargado));
        Assert.True(cargado.HasPrivateKey);
        Assert.DoesNotContain("Contra-Secreta-123", File.ReadAllText(CertService.RutaPwd(dir.Tls)));
        Assert.True(svc.Estado(dir.Tls).Existe);
    }

    [Fact]
    public void ImportarConContrasenaErroneaDiceQueEsIncorrecta()
    {
        using var dir = new CarpetaTemporal();
        var origen = PfxPropio(dir.Ruta, "buena");
        var e = Assert.Throws<CertificadoException>(() => new CertService().ImportarPfx(origen, "mala", dir.Tls));
        Assert.Contains("password", e.Message);
        Assert.DoesNotContain("buena", e.Message);
        Assert.False(Directory.Exists(dir.Tls));
    }

    [Fact]
    public void ImportarSinClavePrivadaSeRechaza()
    {
        using var dir = new CarpetaTemporal();
        var origen = PfxPropio(dir.Ruta, "x", conClave: false);
        var e = Assert.Throws<CertificadoException>(() => new CertService().ImportarPfx(origen, "x", dir.Tls));
        Assert.Contains("private key", e.Message);
    }

    [Fact]
    public void ImportarCaducadoOSinServerAuthSeRechaza()
    {
        using var dir = new CarpetaTemporal();
        var caducado = PfxPropio(dir.Ruta, "x", hasta: DateTimeOffset.UtcNow.AddDays(-2));
        Assert.Contains("expired", Assert.Throws<CertificadoException>(() => new CertService().ImportarPfx(caducado, "x", dir.Tls)).Message);

        var cliente = PfxPropio(dir.Ruta, "x", serverAuth: false);
        Assert.Contains("serverAuth", Assert.Throws<CertificadoException>(() => new CertService().ImportarPfx(cliente, "x", dir.Tls)).Message);

        var noPfx = Path.Combine(dir.Ruta, "basura.pfx");
        File.WriteAllText(noPfx, "no soy un pfx");
        Assert.Throws<CertificadoException>(() => new CertService().ImportarPfx(noPfx, "x", dir.Tls));
        Assert.Throws<CertificadoException>(() => new CertService().ImportarPfx(Path.Combine(dir.Ruta, "no.pfx"), "x", dir.Tls));
    }
}
