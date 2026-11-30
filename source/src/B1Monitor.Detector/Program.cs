using System.Reflection;
using B1Monitor.Detector.Core;
using B1Monitor.Detector.Core.Availability;
using B1Monitor.Common.Sistema.Reales;
using B1Monitor.Common.Validacion;
using B1Monitor.Detector.Core.Config;
using B1Monitor.Detector.Core.Instalacion;
using B1Monitor.Detector.Windows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace B1Monitor.Detector;

public static class Program
{
    public const string NombreServicio = "SeidorB1MonitorDetector";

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
        if (args.Length >= 1 && ArgumentosComando.Comandos.Contains(args[0]))
        {
            return await EjecutarComandoAsync(args).ConfigureAwait(false);
        }
        Console.Error.WriteLine("Uso: B1Monitor.Detector --version | " + ArgumentosRun.Uso + " | " + ArgumentosComando.Uso);
        return 1;
    }

    /// <summary>Subcomandos de instalación (init, validar, probar-backend, alta, install-service, uninstall, status) con el sistema real.</summary>
    private static async Task<int> EjecutarComandoAsync(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        Console.InputEncoding = System.Text.Encoding.UTF8;       // las contraseñas y la cadena llegan por stdin desde PowerShell (UTF-8, a veces con BOM)
        var entorno = new EntornoComando
        {
            Fs = new FileSystemReal(),
            Servicios = new TareaProgramadaReal(),
            Consola = new ConsolaReal(),
            Sonda = new PortProbeLocal(),
            ApiLocal = new ApiLocalHttp(),
            Version = Version,
            RutaExeActual = typeof(Program).Assembly.Location,
        };
        return await new ComandosDetector(entorno).EjecutarAsync(args).ConfigureAwait(false);
    }

    /// <summary>
    /// <c>run</c>: arranca en primer plano (Ctrl+C lo para) o como tarea programada del Programador de tareas, que lo lanza con «dotnet.exe B1Monitor.X.dll run» al arrancar el equipo.
    /// Códigos de salida: 0 correcto, 1 argumentos o config inválidos, 2 fallo de ejecución.
    /// </summary>
    private static async Task<int> EjecutarAsync(IReadOnlyList<string> argumentos)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        var (a, error) = ArgumentosRun.Analizar(argumentos);
        if (a is null)
        {
            Console.Error.WriteLine($"{error} Uso: {ArgumentosRun.Uso}");
            return 1;
        }
        var rutaConfig = Path.GetFullPath(a.Config ?? Path.Combine(AppContext.BaseDirectory, "config.json"));
        DetectorConfig cfg;
        try
        {
            cfg = DetectorConfig.Cargar(rutaConfig);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException)
        {
            Console.Error.WriteLine($"Could not read the configuration {rutaConfig}: {e.Message}");
            return 1;
        }
        if (!CargarTokenInstalado(cfg))
        {
            Console.Error.WriteLine("The detector token is missing (install.token_file). Run 'alta' before starting it.");
            return 1;
        }
        cfg.AsegurarToken(rutaConfig, Console.Error.WriteLine);

        var datos = Path.Combine(AppContext.BaseDirectory, "data");
        var opciones = new DetectorHostOpciones
        {
            Host = a.Host,
            Puerto = a.Puerto,
            Guardar = a.Guardar is null ? null : (a.Guardar.Length == 0 ? datos : Path.GetFullPath(a.Guardar)),
            CarpetaDatos = datos,
            Version = Version,
        };

        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { ContentRootPath = AppContext.BaseDirectory });
        builder.Services.AddSingleton(sp => new DetectorHost(cfg, DependenciasReales(Registro.Crear(sp.GetRequiredService<ILoggerFactory>().CreateLogger("Detector"))), opciones));
        builder.Services.AddHostedService<ServicioDetector>();
        try
        {
            using var host = builder.Build();
            await host.RunAsync().ConfigureAwait(false);
            return 0;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Console.Error.WriteLine($"The detector could not start: {e.Message}");
            return 2;
        }
    }

    /// <summary>
    /// En una instalación hecha con <c>init</c>, el token no está en el config sino en <c>install.token_file</c> (ACL
    /// restringida). Devuelve false si el config lo declara y el fichero falta o está vacío; true si no hay ninguno
    /// declarado (modo manual heredado, el token vive en el config) o si ya se cargó.
    /// </summary>
    private static bool CargarTokenInstalado(DetectorConfig cfg)
    {
        if (cfg.Install?.TokenFile is not { Length: > 0 } ruta)
        {
            return true;
        }
        var token = File.Exists(ruta) ? File.ReadAllText(ruta).Trim() : "";
        if (token.Length == 0)
        {
            return false;
        }
        cfg.Token = token;
        return true;
    }

    private static DetectorDependencias DependenciasReales(Action<string> registro)
    {
        var tabla = new IpHelper();
        return new DetectorDependencias
        {
            TablaTcp = tabla,
            TablaEscucha = tabla,
            Procesos = new ProcessApi(),
            Conector = new ConectorTcp(),
            IpsDelEquipo = RawSocketSource.IpsDelEquipo,
            CrearFuente = ips => new RawSocketSource(ips),
            Registro = registro,
        };
    }
}
