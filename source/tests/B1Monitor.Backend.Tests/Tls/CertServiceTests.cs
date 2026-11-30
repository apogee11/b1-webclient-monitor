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

    // no se puede crear en la prueba un fichero de otro usuario: se simula con un criterio que no acepta al dueño real
    [Fact]
    public void AsegurarCertificadoNoReutilizaUnParDeDuenoNoFiable()
    {
        using var dir = new CarpetaTemporal();
        using var ajeno = new CertService().AsegurarCertificado(dir.Tls);
        var consultas = 0; // se rechaza la primera (la carpeta que ya había); lo creado después se acepta
        using var nuevo = new CertService(duenoFiable: _ => consultas++ > 0).AsegurarCertificado(dir.Tls);
        Assert.NotEqual(CertService.Huella(ajeno), CertService.Huella(nuevo));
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

    // lo mismo que hace un navegador con el .cer importado en «Entidades de certificación raíz de confianza»
    [Fact]
    public void ImportadoComoRaizValidaLaCadenaYLosNombresDelNavegador()
    {
        using var dir = new CarpetaTemporal();
        using var cert = new CertService().GenerarAutofirmado(dir.Tls, ["backend.cliente.local"]);
        using var publico = X509Certificate2.CreateFromPem(cert.ExportCertificatePem());

        using var cadena = new X509Chain();
        cadena.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        cadena.ChainPolicy.CustomTrustStore.Add(publico);
        cadena.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        cadena.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1"));
        Assert.True(cadena.Build(cert), string.Join("; ", cadena.ChainStatus.Select(e => e.StatusInformation)));

        var ips = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(u => u.Address)
            .Where(ip => !ip.IsIPv6LinkLocal).Select(ip => ip.ToString());
        foreach (var nombre in ips.Concat([Environment.MachineName, "localhost", "127.0.0.1", "backend.cliente.local"]))
        {
            Assert.True(cert.MatchesHostname(nombre, allowCommonName: false), nombre);
        }
        Assert.False(cert.MatchesHostname("otro.cliente.local", allowCommonName: false));
    }

    [Fact]
    public void AsegurarCertificadoRegeneraSiNoCubreElNombrePedido()
    {
        using var dir = new CarpetaTemporal();
        var svc = new CertService();
        using var uno = svc.AsegurarCertificado(dir.Tls, ["uno.cliente.local"]);
        using var mismo = svc.AsegurarCertificado(dir.Tls, ["UNO.cliente.local"]);
        Assert.Equal(CertService.Huella(uno), CertService.Huella(mismo));
        using var otro = svc.AsegurarCertificado(dir.Tls, ["dos.cliente.local"]);
        Assert.NotEqual(CertService.Huella(uno), CertService.Huella(otro));
    }
}
