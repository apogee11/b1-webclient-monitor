using System.Globalization;

namespace B1Monitor.Detector.Core.Config;

/// <summary>Argumentos del comando <c>run</c>: <c>--config &lt;ruta&gt; --host &lt;ip&gt; --port &lt;n&gt; --save [carpeta]</c>.</summary>
public sealed class ArgumentosRun
{
    /// <summary>Texto de uso (para los mensajes de error).</summary>
    public const string Uso = "run [--config <ruta>] [--host <ip>] [--port <n>] [--save [<carpeta>]]";

    public string? Config { get; private set; }

    public string? Host { get; private set; }

    public int? Puerto { get; private set; }

    /// <summary><c>--save</c> sin carpeta = la carpeta de datos por defecto (cadena vacía); <c>null</c> = no se pidió.</summary>
    public string? Guardar { get; private set; }

    /// <summary>Analiza lo que sigue a <c>run</c>. Devuelve el motivo si hay un error (opción desconocida, valor ausente o inválido).</summary>
    public static (ArgumentosRun? Argumentos, string? Error) Analizar(IReadOnlyList<string> args)
    {
        var r = new ArgumentosRun();
        for (var i = 0; i < args.Count; i++)
        {
            string? Valor() => i + 1 < args.Count && !args[i + 1].StartsWith("--", StringComparison.Ordinal) ? args[++i] : null;
            switch (args[i])
            {
                case "--config":
                    r.Config = Valor();
                    if (r.Config is null)
                    {
                        return (null, "Missing value for --config.");
                    }
                    break;
                case "--host":
                    r.Host = Valor();
                    if (r.Host is null)
                    {
                        return (null, "Missing value for --host.");
                    }
                    break;
                case "--port":
                    if (!int.TryParse(Valor(), NumberStyles.None, CultureInfo.InvariantCulture, out var puerto) || puerto is < 1 or > 65535)
                    {
                        return (null, "--port must be a number between 1 and 65535.");
                    }
                    r.Puerto = puerto;
                    break;
                case "--save":
                    r.Guardar = Valor() ?? "";
                    break;
                default:
                    return (null, $"Unknown option: {args[i]}");
            }
        }
        return (r, null);
    }
}
