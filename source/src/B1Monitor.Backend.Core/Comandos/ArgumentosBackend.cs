namespace B1Monitor.Backend.Core.Comandos;

/// <summary>
/// Argumentos de los subcomandos de instalación del backend:
/// <c>&lt;comando&gt; --respuestas ruta.ini [--json] [--purge] [--renovar] [--exportar ruta.cer]</c>.
/// (<c>cadena</c> tiene su propio analizador: <see cref="ComandoCadena"/>.)
/// </summary>
public sealed class ArgumentosBackend
{
    public const string Init = "init";
    public const string Validar = "validar";
    public const string Cert = "cert";
    public const string InstallService = "install-service";
    public const string Uninstall = "uninstall";
    public const string Status = "status";

    public static readonly IReadOnlyList<string> Comandos = [Init, Validar, Cert, InstallService, Uninstall, Status];

    public const string Uso = "<init|validar|cert|install-service|uninstall|status> --respuestas <ruta.ini> [--json] " +
                              "[--renovar (cert)] [--exportar <file.cer> (cert)] [--purge (uninstall)]";

    public string Comando { get; private set; } = "";

    public string? Respuestas { get; private set; }

    public bool Json { get; private set; }

    public bool Purge { get; private set; }

    public bool Renovar { get; private set; }

    /// <summary><c>cert --exportar</c>: fichero .cer donde guardar el certificado público.</summary>
    public string? Exportar { get; private set; }

    public static (ArgumentosBackend? Argumentos, string? Error) Analizar(IReadOnlyList<string> args)
    {
        if (args.Count == 0 || !Comandos.Contains(args[0]))
        {
            return (null, args.Count == 0 ? "Missing subcommand." : $"Unknown subcommand: {args[0]}.");
        }
        var r = new ArgumentosBackend { Comando = args[0] };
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
                case "--exportar":
                    if (i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    {
                        return (null, "Missing value for --exportar.");
                    }
                    r.Exportar = args[++i];
                    break;
                case "--renovar":
                    r.Renovar = true;
                    break;
                default:
                    return (null, $"Unknown option: {args[i]}.");
            }
        }
        return (r, null);
    }
}
