namespace B1Monitor.Detector.Core.Instalacion;

/// <summary>Argumentos de los subcomandos de instalación: <c>&lt;comando&gt; [--respuestas ruta.ini] [--json] [--purge] [--forzar] [--token-stdin]</c>.</summary>
public sealed class ArgumentosComando
{
    public const string Init = "init";
    public const string Validar = "validar";
    public const string ProbarBackend = "probar-backend";
    public const string Alta = "alta";
    public const string InstallService = "install-service";
    public const string Uninstall = "uninstall";
    public const string Status = "status";
    public const string AnalizarCadena = "analizar-cadena";
    public const string HuellaBackend = "huella-backend";

    public static readonly IReadOnlyList<string> Comandos = [Init, Validar, ProbarBackend, Alta, InstallService, Uninstall, Status, AnalizarCadena, HuellaBackend];

    public const string Uso = "<init|validar|probar-backend|alta|install-service|uninstall|status> --respuestas <ruta.ini> [--json] " +
                              "[--purge (uninstall)] [--forzar (alta)] [--token-stdin (alta, probar-backend)] | analizar-cadena --cadena-stdin [--json] | huella-backend --url https://<servidor>[:puerto] [--json]";

    public string Comando { get; private set; } = "";

    public string? Respuestas { get; private set; }

    public bool Json { get; private set; }

    public bool Purge { get; private set; }

    public bool Forzar { get; private set; }

    public bool TokenStdin { get; private set; }

    public bool CadenaStdin { get; private set; }

    /// <summary>Dirección del servidor central (<c>https://servidor[:puerto]</c>) para <c>huella-backend</c>.</summary>
    public string? Url { get; private set; }

    /// <summary>Analiza <c>[comando, opciones...]</c>. Devuelve el motivo si hay un error.</summary>
    public static (ArgumentosComando? Argumentos, string? Error) Analizar(IReadOnlyList<string> args)
    {
        if (args.Count == 0 || !Comandos.Contains(args[0]))
        {
            return (null, args.Count == 0 ? "Missing subcommand." : $"Unknown subcommand: {args[0]}.");
        }
        var r = new ArgumentosComando { Comando = args[0] };
        for (var i = 1; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--respuestas":
                    if (i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    {
                        return (null, "Missing value for --respuestas.");
                    }
                    r.Respuestas = args[++i];
                    break;
                case "--json":
                    r.Json = true;
                    break;
                case "--purge":
                    r.Purge = true;
                    break;
                case "--forzar":
                    r.Forzar = true;
                    break;
                case "--token-stdin":
                    r.TokenStdin = true;
                    break;
                case "--cadena-stdin":
                    r.CadenaStdin = true;
                    break;
                case "--url":
                    if (i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    {
                        return (null, "Missing value for --url.");
                    }
                    r.Url = args[++i];
                    break;
                default:
                    return (null, $"Unknown option: {args[i]}.");
            }
        }
        return (r, null);
    }
}
