using B1Monitor.Detector.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace B1Monitor.Detector;

/// <summary>Une el anfitrión del detector con el ciclo de vida del host genérico (Ctrl+C en consola, parar en el servicio de Windows).</summary>
public sealed class ServicioDetector : IHostedService
{
    private readonly DetectorHost _detector;

    public ServicioDetector(DetectorHost detector) => _detector = detector;

    public Task StartAsync(CancellationToken cancelacion) => _detector.IniciarAsync();

    public Task StopAsync(CancellationToken cancelacion) => _detector.DetenerAsync();
}

/// <summary>Puente de los mensajes del detector al registro del host (consola o Registro de eventos de Windows).</summary>
internal static class Registro
{
    public static Action<string> Crear(ILogger logger) => mensaje =>
    {
        if (mensaje.StartsWith("WARNING", StringComparison.Ordinal) || mensaje.StartsWith("ERROR", StringComparison.Ordinal))
        {
            logger.LogWarning("{Mensaje}", mensaje);
        }
        else
        {
            logger.LogInformation("{Mensaje}", mensaje);
        }
    };
}
