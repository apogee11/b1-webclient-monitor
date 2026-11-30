using System.Text.Json;
using B1Monitor.Common.Enroll;
using B1Monitor.Common.Sistema;
using B1Monitor.Common.Validacion;

namespace B1Monitor.Detector.Core.Instalacion;

/// <summary>La API local del detector vista desde los subcomandos (<c>install-service</c> y <c>status</c>).</summary>
public interface IApiLocal
{
    /// <summary>
    /// ¿Responde NUESTRO detector en ese puerto? <c>GET /api/config</c> con el token de la instalación y el <c>name</c> esperado:
    /// otro proceso que ocupe el puerto no conoce el token, así que un <c>/api/health</c> abierto no basta.
    /// </summary>
    Task<bool> ComprobarDetectorAsync(int puerto, string token, string nombre, CancellationToken ct);

    /// <summary><c>GET /api/status</c> con el token del detector, o null si no responde o lo rechaza.</summary>
    Task<JsonElement?> EstadoAsync(int puerto, string token, CancellationToken ct);
}

/// <summary>Todo lo que los subcomandos necesitan del sistema, inyectable: en producción son las versiones reales, en las pruebas dobles.</summary>
public sealed class EntornoComando
{
    public required IFileSystem Fs { get; init; }

    public required IServiceManager Servicios { get; init; }

    public required IConsole Consola { get; init; }

    public required IPortProbe Sonda { get; init; }

    public required IApiLocal ApiLocal { get; init; }

    /// <summary>Versión de este ejecutable (la que se muestra en <c>status</c> y se manda al backend en el alta).</summary>
    public required string Version { get; init; }

    /// <summary>Ruta de este ejecutable, para informar de su tamaño antes de instalar.</summary>
    public string RutaExeActual { get; init; } = "";

    /// <summary>De dónde se lee el token en modo manual (<c>--token-stdin</c>): una línea de la entrada estándar.</summary>
    public Func<string?> LeerEntrada { get; init; } = () => Console.In.ReadLine()?.TrimStart((char)0xFEFF);   // PowerShell 5.1 puede anteponer un BOM UTF-8 a la entrada

    public OpcionesEnroll OpcionesAlta { get; init; } = new();

    /// <summary>Lee la huella del certificado del servidor central (<c>huella-backend</c>): host, puerto. Por defecto, apretón TLS real.</summary>
    public Func<string, int, CancellationToken, Task<string>> ObtenerHuella { get; init; } = (host, puerto, ct) => B1Monitor.Common.Tls.HuellaServidor.ObtenerAsync(host, puerto, ct);

    /// <summary>Comprobaciones de <c>/api/health</c> tras arrancar el servicio y la espera entre ellas.</summary>
    public int IntentosSalud { get; init; } = 30;

    public TimeSpan EsperaSalud { get; init; } = TimeSpan.FromSeconds(1);

    public Func<TimeSpan, CancellationToken, Task> Esperar { get; init; } = Task.Delay;
}
