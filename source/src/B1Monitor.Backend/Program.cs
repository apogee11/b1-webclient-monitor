using System.Reflection;
using B1Monitor.Backend.Core.Comandos;
using B1Monitor.Backend.Core.Http;
using B1Monitor.Backend.Core.Tls;
using B1Monitor.Common.Sistema.Reales;
using B1Monitor.Common.Validacion;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace B1Monitor.Backend;

public static class Program
{
    public const string NombreServicio = "SeidorB1MonitorBackend";
    public const string Uso = "B1Monitor.Backend run [--config <config.json>] [--host <ip>] [--port <n>] [--http] [--save [carpeta]]";

    public static string Version =>
        (Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0")
            .Split('+')[0];

    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--version")
        {
            Console.WriteLine(Version);
            return 0;
        }
        if (args.Length >= 1 && args[0] == "run")
        {
            return await EjecutarAsync(args.Skip(1).ToList()).ConfigureAwait(false);
        }
        if (args.Length >= 1 && args[0] == "cadena")
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            Console.InputEncoding = System.Text.Encoding.UTF8;       // la clave de alta llega por stdin desde PowerShell (UTF-8, a veces con BOM)
            return ComandoCadena.Ejecutar(args.Skip(1).ToList(), AppContext.BaseDirectory, Console.Out, Console.Error);
        }
        if (args.Length >= 1 && ArgumentosBackend.Comandos.Contains(args[0]))
        {
            return await EjecutarComandoAsync(args).ConfigureAwait(false);
        }
        Console.Error.WriteLine("Uso: B1Monitor.Backend --version | " + Uso + " | " + ComandoCadena.Uso + " | " + ArgumentosBackend.Uso);
        return 1;
    }

    /// <summary>Subcomandos de instalación (init, validar, cert, install-service, uninstall, status) con el sistema real.</summary>
    private static async Task<int> EjecutarComandoAsync(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        Console.InputEncoding = System.Text.Encoding.UTF8;       // las contraseñas y la cadena llegan por stdin desde PowerShell (UTF-8, a veces con BOM)
        var fs = new FileSystemReal();
        var entorno = new EntornoBackend
        {
            Fs = fs,
            Servicios = new TareaProgramadaReal(),
            Perfiles = new PerfilServicioReal(),
            Consola = new ConsolaReal(),
            Sonda = new PortProbeLocal(),
            Api = new ApiBackendHttp(),
            Certificados = new CertificadosBackendReal(new CertService(fs)),
            Version = Version,
            RutaExeActual = typeof(Program).Assembly.Location,
        };
        return await new ComandosBackend(entorno).EjecutarAsync(args).ConfigureAwait(false);
    }

    /// <summary>
    /// <c>run</c>: arranca en primer plano (Ctrl+C lo para) o como tarea programada del Programador de tareas, que lo lanza con «dotnet.exe B1Monitor.X.dll run» al arrancar el equipo.
    /// Códigos de salida: 0 correcto, 1 argumentos o config inválidos, 2 fallo de ejecución.
    /// </summary>
    private static async Task<int> EjecutarAsync(IReadOnlyList<string> argumentos)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        string? config = null, host = null, guardar = null;
        int? puerto = null;
        var http = false;
        for (var i = 0; i < argumentos.Count; i++)
        {
            switch (argumentos[i])
            {
                case "--config" when i + 1 < argumentos.Count:
                    config = argumentos[++i];
                    break;
                case "--host" when i + 1 < argumentos.Count:
                    host = argumentos[++i];
                    break;
                case "--port" when i + 1 < argumentos.Count && int.TryParse(argumentos[i + 1], out var p) && p is >= 0 and <= 65535:
                    puerto = p;
                    i++;
                    break;
                case "--http":
                    http = true;
                    break;
                case "--save":
                    guardar = i + 1 < argumentos.Count && !argumentos[i + 1].StartsWith("--", StringComparison.Ordinal)
                        ? Path.GetFullPath(argumentos[++i]) : Path.Combine(AppContext.BaseDirectory, "data");
                    break;
                default:
                    Console.Error.WriteLine($"Invalid argument: {argumentos[i]}. Usage: {Uso}");
                    return 1;
            }
        }
        var rutaConfig = Path.GetFullPath(config ?? Path.Combine(AppContext.BaseDirectory, "config.json"));
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { ContentRootPath = AppContext.BaseDirectory });
        builder.Services.AddSingleton(sp =>
        {
            var logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger("Backend");
            Action<string> log = m => logger.LogInformation("{Mensaje}", m);
            var opciones = BackendConfig.Cargar(rutaConfig, AppContext.BaseDirectory, http, host, puerto, guardar, log);
            return new BackendApp(opciones);
        });
        builder.Services.AddHostedService<ServicioBackend>();
        try
        {
            using var anfitrion = builder.Build();
            await anfitrion.RunAsync().ConfigureAwait(false);
            return 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            Console.Error.WriteLine($"Could not read the configuration {rutaConfig}: {e.Message}");
            RegistrarFalloDeArranque(rutaConfig, e);
            return 1;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Console.Error.WriteLine($"The backend could not start: {e.Message}");
            RegistrarFalloDeArranque(rutaConfig, e);
            return 2;
        }
    }

    /// <summary>
    /// Un servicio no tiene consola y su cuenta virtual no puede crear la fuente del Registro de eventos: el motivo de un fallo
    /// de arranque se deja en <c>arranque-error.log</c> junto al config (carpeta de datos, con ACL). Nunca lleva secretos: solo el error.
    /// </summary>
    private static void RegistrarFalloDeArranque(string rutaConfig, Exception e)
    {
        try
        {
            File.AppendAllText(Path.Combine(Path.GetDirectoryName(rutaConfig)!, "arranque-error.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {e}{Environment.NewLine}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // sin dónde escribir: nada más que hacer
        }
    }
}
