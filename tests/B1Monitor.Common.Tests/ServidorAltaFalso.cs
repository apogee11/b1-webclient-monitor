using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using B1Monitor.Common.Tls;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;

namespace B1Monitor.Common.Tests;

/// <summary>Una petición recibida por el servidor falso (sin cabeceras).</summary>
public sealed record PeticionRecibida(string Ruta, string Cuerpo);

/// <summary>
/// Backend falso en proceso con TLS autofirmado que implementa el contrato del ADR 0006: <c>/api/enroll/check</c>
/// (200 {valid:true} o 401) y <c>/api/enroll</c> (200 {name,token,ingest_url}, 401, 409, 429 con Retry-After).
/// Un código es de un solo uso. Puerto elegido libre dentro de 18000-18999.
/// </summary>
public sealed class ServidorAltaFalso : IAsyncDisposable
{
    public const string TokenEmitido = "test-token-0001";

    // Common.Tests e Install.Tests compilan este fichero y se ejecutan en paralelo: cada ensamblado arranca en un tramo
    // propio (según su nombre) y además se comprueba que el puerto esté libre antes de usarlo.
    private static int _siguientePuerto = 18400 + (System.Reflection.Assembly.GetExecutingAssembly().GetName().Name!.Sum(c => c) % 6) * 10;

    private readonly WebApplication _app;
    private readonly HashSet<string> _codigosValidos;
    private readonly HashSet<string> _nombresUsados = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<PeticionRecibida> _peticiones = [];
    private readonly object _candado = new();
    private int _rechazosPendientes;

    public int Puerto { get; }

    public string Huella { get; }

    /// <summary>Segundos que anuncia <c>Retry-After</c> en los 429 forzados.</summary>
    public int RetryAfterSegundos { get; set; } = 7;

    /// <summary>Si es true, <c>GET /api/version</c> responde 200 con la versión; si no, 404 (como el backend Python heredado).</summary>
    public bool ExponerVersion { get; set; }

    /// <summary>Si no es null, el alta devuelve este <c>name</c> en vez del pedido (un backend que normaliza el nombre).</summary>
    public string? NombreDevuelto { get; set; }

    /// <summary>Si no es null, el alta devuelve este <c>ingest_url</c> en vez de la dirección del propio servidor.</summary>
    public string? IngestUrlDevuelta { get; set; }

    private static int SiguientePuertoLibre()
    {
        for (var i = 0; i < 60; i++)
        {
            var p = Interlocked.Increment(ref _siguientePuerto);
            try
            {
                using var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, p);
                l.Start();
                return p;
            }
            catch (System.Net.Sockets.SocketException)
            {
                // ocupado: se prueba el siguiente
            }
        }
        throw new InvalidOperationException("Sin puertos libres para el servidor de alta falso.");
    }

    public ServidorAltaFalso(string codigoValido)
    {
        _codigosValidos = new(StringComparer.OrdinalIgnoreCase) { codigoValido };
        var (cert, huella) = CrearCertificado();
        Huella = huella;
        Puerto = SiguientePuertoLibre();

        var b = WebApplication.CreateSlimBuilder();
        b.Logging.ClearProviders();
        b.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, Puerto, o =>
        {
            o.Protocols = HttpProtocols.Http1;
            o.UseHttps(cert);
        }));
        _app = b.Build();
        _app.MapPost("/api/enroll/check", (Delegate)((HttpContext c) => Tratar(c, consumir: false)));
        _app.MapPost("/api/enroll", (Delegate)((HttpContext c) => Tratar(c, consumir: true)));
        _app.MapGet("/api/version", (Delegate)((HttpContext _) => ExponerVersion ? Results.Json(new { version = "9.9.9-prueba", fingerprint = Huella }) : Results.NotFound()));
        _app.StartAsync().GetAwaiter().GetResult();
    }

    /// <summary>Hace que las próximas <paramref name="veces"/> peticiones respondan 429 (aunque el código sea bueno).</summary>
    public void Rechazar429(int veces) => _rechazosPendientes = veces;

    /// <summary>Da de alta otro código válido de un solo uso.</summary>
    public void NuevoCodigo(string codigo)
    {
        lock (_candado)
        {
            _codigosValidos.Add(codigo);
        }
    }

    public IReadOnlyList<PeticionRecibida> Peticiones
    {
        get
        {
            lock (_candado)
            {
                return [.. _peticiones];
            }
        }
    }

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();

    private async Task<IResult> Tratar(HttpContext c, bool consumir)
    {
        using var lector = new StreamReader(c.Request.Body);
        var texto = await lector.ReadToEndAsync();
        lock (_candado)
        {
            _peticiones.Add(new PeticionRecibida(c.Request.Path, texto));
        }
        using var doc = JsonDocument.Parse(texto);
        var raiz = doc.RootElement;
        var codigo = raiz.TryGetProperty("code", out var cod) ? cod.GetString() ?? "" : "";

        if (_rechazosPendientes > 0)
        {
            _rechazosPendientes--;
            c.Response.Headers.RetryAfter = RetryAfterSegundos.ToString();
            return Results.StatusCode(StatusCodes.Status429TooManyRequests);
        }
        lock (_candado)
        {
            if (!_codigosValidos.Contains(codigo))
            {
                return Results.Unauthorized();
            }
            if (!consumir)
            {
                return Results.Json(new { valid = true });
            }
            var nombre = raiz.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
            if (!_nombresUsados.Add(nombre))
            {
                return Results.Conflict();
            }
            _codigosValidos.Remove(codigo);
            return Results.Json(new { name = NombreDevuelto ?? nombre, token = TokenEmitido, ingest_url = IngestUrlDevuelta ?? $"https://127.0.0.1:{Puerto}/api/ingest" });
        }
    }

    /// <summary>Certificado autofirmado persistente (SChannel no usa claves efímeras) y su huella SHA-256.</summary>
    public static (X509Certificate2 Cert, string Huella) CrearCertificado()
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        san.AddDnsName("localhost");
        req.CertificateExtensions.Add(san.Build());
        using var efimero = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
        var cert = X509CertificateLoader.LoadPkcs12(efimero.Export(X509ContentType.Pfx), null);
        return (cert, ValidacionTls.Huella(cert));
    }
}
