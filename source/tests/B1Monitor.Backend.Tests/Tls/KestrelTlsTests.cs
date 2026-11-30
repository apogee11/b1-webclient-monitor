using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using B1Monitor.Backend.Core.Tls;
using B1Monitor.Common.Tls;
using B1Monitor.Contracts;

namespace B1Monitor.Backend.Tests.Tls;

public class KestrelTlsTests
{
    private static HttpClient Cliente(RemoteCertificateValidationCallback validacion, SslProtocols? protocolos = null)
    {
        var ssl = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = validacion };
        if (protocolos is not null)
        {
            ssl.EnabledSslProtocols = protocolos.Value;
        }
        return new HttpClient(new SocketsHttpHandler { SslOptions = ssl, UseProxy = false }) { Timeout = TimeSpan.FromSeconds(15) };
    }

    private static (CarpetaTemporal Dir, X509Certificate2 Cert) Autofirmado()
    {
        var dir = new CarpetaTemporal();
        return (dir, new CertService().AsegurarCertificado(dir.Tls));
    }

    [Fact]
    public async Task ElClienteConPinningAceptaLaHuellaCorrectaYVersionLaExpone()
    {
        var (dir, cert) = Autofirmado();
        using var _ = dir;
        using var __ = cert;
        await using var servidor = new ServidorTlsPrueba(cert);
        var huella = CertService.Huella(cert);

        X509Certificate? visto = null;
        using var http = Cliente((_, c, _, _) =>
        {
            visto = c is null ? null : new X509Certificate2(c);
            return ValidacionTls.CrearCallback(huella)(null!, c, null, SslPolicyErrors.RemoteCertificateChainErrors);
        });
        var texto = await http.GetStringAsync(servidor.Url + "/api/version");

        Assert.NotNull(visto);
        using var json = JsonDocument.Parse(texto);
        var raiz = json.RootElement;
        Assert.Equal(ContratoVersion.Actual, raiz.GetProperty("contract").GetInt32());
        Assert.Equal(Environment.MachineName, raiz.GetProperty("name").GetString());
        Assert.False(string.IsNullOrWhiteSpace(raiz.GetProperty("version").GetString()));
        Assert.Equal(ValidacionTls.Huella(visto!), raiz.GetProperty("tls").GetProperty("fingerprint_sha256").GetString());
        Assert.Equal(huella, raiz.GetProperty("tls").GetProperty("fingerprint_sha256").GetString());
        Assert.True(DateTimeOffset.Parse(raiz.GetProperty("tls").GetProperty("not_after").GetString()!) > DateTimeOffset.UtcNow.AddYears(4));
    }

    [Fact]
    public async Task ElClienteRechazaOtraHuellaYElAutofirmadoSinPinNiCa()
    {
        var (dir, cert) = Autofirmado();
        using var _ = dir;
        using var __ = cert;
        await using var servidor = new ServidorTlsPrueba(cert);

        using (var otra = Cliente(ValidacionTls.CrearCallback(new string('a', 64))))
        {
            await Assert.ThrowsAsync<HttpRequestException>(() => otra.GetStringAsync(servidor.Url + "/api/version"));
        }
        using (var sinPin = Cliente(ValidacionTls.CrearCallback(null)))
        {
            await Assert.ThrowsAsync<HttpRequestException>(() => sinPin.GetStringAsync(servidor.Url + "/api/version"));
        }
    }

    [Fact]
    public async Task NiLaRespuestaNiElCertificadoPublicoContienenSecretos()
    {
        var (dir, cert) = Autofirmado();
        using var _ = dir;
        using var __ = cert;
        await using var servidor = new ServidorTlsPrueba(cert);
        using var http = Cliente(ValidacionTls.CrearCallback(CertService.Huella(cert)));
        var texto = await http.GetStringAsync(servidor.Url + "/api/version");

        var contrasena = System.Text.Encoding.UTF8.GetString(System.Security.Cryptography.ProtectedData.Unprotect(
            Convert.FromBase64String(File.ReadAllText(CertService.RutaPwd(dir.Tls)).Trim()),
            "SeidorB1Monitor.tls.v1"u8.ToArray(), System.Security.Cryptography.DataProtectionScope.LocalMachine));
        Assert.DoesNotContain(contrasena, texto);
        Assert.DoesNotContain("PRIVATE", texto, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("pfx", texto, StringComparison.OrdinalIgnoreCase);
        Assert.False(new CertService().Estado(dir.Tls).ToString()!.Contains(contrasena, StringComparison.Ordinal));
    }

    [Fact]
    public async Task TlsAntiguoSeRechaza()
    {
        var (dir, cert) = Autofirmado();
        using var _ = dir;
        using var __ = cert;
        await using var servidor = new ServidorTlsPrueba(cert);
        using var http = Cliente(ValidacionTls.CrearCallback(CertService.Huella(cert)),
#pragma warning disable SYSLIB0039 // se prueba a propósito que el servidor rechaza TLS 1.0/1.1
            SslProtocols.Tls | SslProtocols.Tls11);
#pragma warning restore SYSLIB0039
        await Assert.ThrowsAnyAsync<Exception>(() => http.GetStringAsync(servidor.Url + "/api/version"));
    }

    [Fact]
    public async Task Tls12FuncionaConElAutofirmado()
    {
        var (dir, cert) = Autofirmado();
        using var _ = dir;
        using var __ = cert;
        await using var servidor = new ServidorTlsPrueba(cert);
        using var http = Cliente(ValidacionTls.CrearCallback(CertService.Huella(cert)), SslProtocols.Tls12);
        Assert.Contains("fingerprint_sha256", await http.GetStringAsync(servidor.Url + "/api/version"));
    }

    [Fact]
    public async Task UnCertificadoEphemeralNoSirveParaElHandshakeDeSchannel()
    {
        // Justifica el uso de MachineKeySet en CertService.Cargar: con EphemeralKeySet SChannel no puede firmar el handshake.
        using var dir = new CarpetaTemporal();
        var svc = new CertService();
        svc.GenerarAutofirmado(dir.Tls).Dispose();
        var contrasena = System.Text.Encoding.UTF8.GetString(System.Security.Cryptography.ProtectedData.Unprotect(
            Convert.FromBase64String(File.ReadAllText(CertService.RutaPwd(dir.Tls)).Trim()),
            "SeidorB1Monitor.tls.v1"u8.ToArray(), System.Security.Cryptography.DataProtectionScope.LocalMachine));
        using var efimero = X509CertificateLoader.LoadPkcs12FromFile(CertService.RutaPfx(dir.Tls), contrasena, X509KeyStorageFlags.EphemeralKeySet);
        await using var servidor = new ServidorTlsPrueba(efimero);
        using var http = Cliente(ValidacionTls.CrearCallback(CertService.Huella(efimero)));
        await Assert.ThrowsAnyAsync<Exception>(() => http.GetStringAsync(servidor.Url + "/api/version"));
    }

    [Fact]
    public void UnHostInvalidoDeEscuchaSeRechaza()
    {
        var opciones = new Microsoft.AspNetCore.Server.Kestrel.Core.KestrelServerOptions();
        Assert.Throws<ArgumentException>(() => opciones.ConfigurarHttps("no es host", 18590, null!));
    }
}
