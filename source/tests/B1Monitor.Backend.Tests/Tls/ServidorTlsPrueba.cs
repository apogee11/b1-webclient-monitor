using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using B1Monitor.Backend.Core.Endpoints;
using B1Monitor.Backend.Core.Tls;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace B1Monitor.Backend.Tests.Tls;

/// <summary>Carpeta temporal que se borra al terminar.</summary>
internal sealed class CarpetaTemporal : IDisposable
{
    public string Ruta { get; } = Path.Combine(Path.GetTempPath(), "b1m-tls-" + Guid.NewGuid().ToString("N")[..10]);

    public string Tls => Path.Combine(Ruta, "tls");

    public CarpetaTemporal() => Directory.CreateDirectory(Ruta);

    public void Dispose()
    {
        try
        {
            Directory.Delete(Ruta, true);
        }
        catch (IOException)
        {
            // best effort
        }
    }
}

/// <summary>Reserva puertos de prueba en 18500-18599 (nunca 8898/8899/8901/443 ni puertos de SAP).</summary>
internal static class PuertoPrueba
{
    private static int _siguiente = 18500;
    private static readonly object Cerrojo = new();

    public static int Obtener()
    {
        lock (Cerrojo)
        {
            for (var i = 0; i < 99; i++)
            {
                var p = _siguiente++;
                if (_siguiente > 18599)
                {
                    _siguiente = 18500;
                }
                try
                {
                    using var l = new TcpListener(IPAddress.Loopback, p);
                    l.Start();
                    return p;
                }
                catch (SocketException)
                {
                    // ocupado: probar el siguiente
                }
            }
        }
        throw new InvalidOperationException("Sin puertos libres en 18500-18599.");
    }
}

/// <summary>Kestrel real con HTTPS en loopback y <c>/api/version</c>.</summary>
internal sealed class ServidorTlsPrueba : IAsyncDisposable
{
    private readonly WebApplication _app;

    public int Puerto { get; }

    public ServidorTlsPrueba(X509Certificate2 certificado)
    {
        Puerto = PuertoPrueba.Obtener();
        var constructor = WebApplication.CreateBuilder();
        constructor.Logging.ClearProviders();
        constructor.WebHost.ConfigureKestrel(o => o.ConfigurarHttps("127.0.0.1", Puerto, certificado));
        constructor.Services.AddSingleton<IHuellaServidor>(new HuellaServidor(
            CertService.Huella(certificado), new DateTimeOffset(certificado.NotAfter.ToUniversalTime())));
        _app = constructor.Build();
        _app.MapVersion();
        _app.Start();
    }

    public string Url => $"https://127.0.0.1:{Puerto}";

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
