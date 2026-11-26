using System.Globalization;
using System.Text.Json;
using B1Monitor.Backend.Core.Enrollment;
using B1Monitor.Backend.Core.Http;
using B1Monitor.Backend.Core.Tls;
using B1Monitor.Common.Conexion;

namespace B1Monitor.Backend.Core.Comandos;

/// <summary>
/// <c>cadena [--config f] [--nuevo-codigo] [--ttl 24h] [--etiqueta x] [--reemplazar] [--host nombre] [--json]</c>: escribe un
/// código de alta de un solo uso en la BD y muestra la cadena de conexión
/// (<c>b1monitor://host:puerto?v=1&amp;fp=HUELLA&amp;code=CODIGO</c>). Es lo único que imprime el código en claro.
/// </summary>
public static class ComandoCadena
{
    public const string Uso = "B1Monitor.Backend cadena [--config <config.json> | --respuestas <ruta.ini>] [--ttl 24h|90m|7d|<segundos>] [--etiqueta <texto>] [--reemplazar] [--host <nombre>] [--clave-stdin] [--json]";

    public static int Ejecutar(IReadOnlyList<string> args, string carpetaExe, TextWriter salida, TextWriter error, TextReader? entrada = null)
    {
        string? config = null, etiqueta = null, host = null, respuestas = null;
        TimeSpan? ttl = null;
        var json = false;
        var reemplazar = false;
        var claveStdin = false;
        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--config" when i + 1 < args.Count:
                    config = args[++i];
                    break;
                case "--respuestas" when i + 1 < args.Count:
                    respuestas = args[++i];
                    break;
                case "--etiqueta" when i + 1 < args.Count:
                    etiqueta = args[++i];
                    break;
                case "--host" when i + 1 < args.Count:
                    host = args[++i];
                    break;
                case "--ttl" when i + 1 < args.Count:
                    ttl = AnalizarTtl(args[++i]);
                    if (ttl is null)
                    {
                        error.WriteLine("The expiry must be a number followed by m, h or d (e.g. 24h), or seconds.");
                        return 1;
                    }
                    break;
                case "--nuevo-codigo":
                    break; // es el comportamiento por defecto; se admite por claridad
                case "--reemplazar":
                    reemplazar = true;
                    break;
                case "--json":
                    json = true;
                    break;
                case "--clave-stdin":
                    claveStdin = true;
                    break;
                default:
                    error.WriteLine($"Invalid argument: {args[i]}. Usage: {Uso}");
                    return 1;
            }
        }
        if (respuestas is not null)
        {
            // las mismas respuestas con las que se instaló: de ahí salen la carpeta de datos (config.json) y el nombre público
            try
            {
                var r = B1Monitor.Common.Configuracion.Respuestas.Leer(File.ReadAllText(respuestas));
                config ??= Path.Combine(r.RutaDatos, "config.json");
                host ??= r.ServidorHostPublico.Length > 0 ? r.ServidorHostPublico : null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException)
            {
                error.WriteLine($"Could not read the answers file {respuestas}: {e.Message}");
                return 1;
            }
        }
        var ruta = Path.GetFullPath(config ?? Path.Combine(carpetaExe, "config.json"));
        BackendOptions opciones;
        try
        {
            opciones = BackendConfig.Cargar(ruta, carpetaExe, http: false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or CertificadoException)
        {
            error.WriteLine($"Could not prepare the configuration or the certificate ({ruta}): {e.Message}");
            return 2;
        }
        if (opciones.Certificado is not { } cert)
        {
            error.WriteLine("The configuration has TLS turned off: there is no certificate whose fingerprint can go in the string.");
            return 1;
        }
        try
        {
            using var altas = new EnrollmentStore(opciones.StorePath);
            string codigoCadena;
            double expiraEn;
            if (claveStdin)
            {
                var clave = (entrada ?? Console.In).ReadLine()?.Trim().TrimStart((char)0xFEFF);
                if (!altas.AsegurarClavePermanente(clave))
                {
                    error.WriteLine("The enrollment key must have the format XXXX-XXXX-XXXX (letters and digits, no I, L, O or U).");
                    return 1;
                }
                codigoCadena = EnrollmentStore.Normalizar(clave)!;
                expiraEn = EnrollmentStore.SinCaducidad;
            }
            else
            {
                var creado = altas.CrearCodigo(ttl, etiqueta, "cli", reemplazar);
                codigoCadena = creado.Codigo;
                expiraEn = creado.ExpiraEn;
            }
            var cadena = CadenaConexion.Crear(host ?? opciones.PublicHost ?? Environment.MachineName, opciones.ListenPort,
                CertService.Huella(cert), codigoCadena).Generar();
            var expira = DateTimeOffset.FromUnixTimeSeconds((long)expiraEn).ToLocalTime();
            if (json)
            {
                salida.WriteLine(JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["paso"] = "cadena",
                    ["estado"] = "ok",
                    ["mensaje"] = claveStdin ? "Connection string with the shared enrollment key (reusable, never expires)." : $"Connection string generated; valid until {expira:yyyy-MM-dd HH:mm}, single use.",
                    ["cadena"] = cadena,
                    ["expira"] = expiraEn,
                }));
            }
            else
            {
                salida.WriteLine(cadena);
                error.WriteLine(claveStdin ? "Shared enrollment key: reusable, never expires." : $"Valid until {expira.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}, single use. Paste it into the detector installer.");
            }
            return 0;
        }
        catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or ArgumentOutOfRangeException or IOException)
        {
            error.WriteLine($"Could not create the enrollment code: {e.Message}");
            return 2;
        }
    }

    internal static TimeSpan? AnalizarTtl(string texto)
    {
        texto = texto.Trim().ToLowerInvariant();
        if (texto.Length == 0)
        {
            return null;
        }
        var factor = texto[^1] switch { 'm' => 60.0, 'h' => 3600.0, 'd' => 86400.0, _ => 1.0 };
        var numero = char.IsDigit(texto[^1]) ? texto : texto[..^1];
        return double.TryParse(numero, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && n > 0 ? TimeSpan.FromSeconds(n * factor) : null;
    }
}
