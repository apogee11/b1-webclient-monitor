using System.Text.RegularExpressions;
using B1Monitor.Common.Tls;

namespace B1Monitor.Common.Conexion;

/// <summary>La cadena de conexión no se puede interpretar. El mensaje nunca contiene el código de alta.</summary>
public sealed class CadenaConexionInvalidaException(string mensaje) : FormatException(mensaje);

/// <summary>
/// Cadena de conexión del backend (ADR 0005): <c>b1monitor://host:puerto?v=1&amp;fp=&lt;64 hex&gt;&amp;code=XXXX-XXXX-XXXX</c>.
/// La huella se guarda normalizada (minúsculas, sin separadores) y el código en mayúsculas.
/// <see cref="ToString"/> enmascara el código: solo <see cref="Generar"/> devuelve la cadena completa.
/// </summary>
public sealed partial record CadenaConexion(string Host, int Puerto, string Huella, string Codigo)
{
    public const string Esquema = "b1monitor://";
    public const int VersionActual = 1;

    [GeneratedRegex("^[A-Za-z0-9]{4}-[A-Za-z0-9]{4}-[A-Za-z0-9]{4}$")]
    private static partial Regex PatronCodigo();

    /// <summary>Crea y valida una cadena a partir de sus piezas (la huella se normaliza, el código se pasa a mayúsculas).</summary>
    public static CadenaConexion Crear(string host, int puerto, string huella, string codigo)
    {
        host = (host ?? "").Trim();
        if (host.Length == 0 || host.Any(c => char.IsWhiteSpace(c) || c is '/' or '?' or '#' or '@' or '&' or '[' or ']'))
        {
            throw new CadenaConexionInvalidaException("The server is not valid: type a name or an IP with no slashes or spaces.");
        }
        if (puerto is < 1 or > 65535)
        {
            throw new CadenaConexionInvalidaException("The port must be between 1 and 65535.");
        }
        if (ErrorHuella(huella) is { } errorHuella)
        {
            throw new CadenaConexionInvalidaException(errorHuella);
        }
        if (ErrorCodigo(codigo) is { } errorCodigo)
        {
            throw new CadenaConexionInvalidaException(errorCodigo);
        }
        return new CadenaConexion(host, puerto, ValidacionTls.NormalizarHuella(huella)!, codigo.Trim().ToUpperInvariant());
    }

    /// <summary>Interpreta el texto; lanza <see cref="CadenaConexionInvalidaException"/> con un motivo claro si no es válido.</summary>
    public static CadenaConexion Analizar(string? texto)
    {
        var s = (texto ?? "").Trim();
        if (s.Length == 0)
        {
            throw new CadenaConexionInvalidaException("The connection string is empty.");
        }
        if (!s.StartsWith(Esquema, StringComparison.OrdinalIgnoreCase))
        {
            throw new CadenaConexionInvalidaException($"The connection string must start with {Esquema}");
        }
        var resto = s[Esquema.Length..];
        var q = resto.IndexOf('?');
        if (q < 0)
        {
            throw new CadenaConexionInvalidaException("The string is missing parameters (v, fp and code).");
        }
        var (host, puerto) = SepararAutoridad(resto[..q]);

        var parametros = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var par in resto[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var i = par.IndexOf('=');
            if (i <= 0)
            {
                throw new CadenaConexionInvalidaException("A parameter is malformed (expected name=value).");
            }
            if (!parametros.TryAdd(par[..i], Uri.UnescapeDataString(par[(i + 1)..])))
            {
                throw new CadenaConexionInvalidaException($"The parameter '{par[..i]}' is repeated.");
            }
        }

        if (!parametros.TryGetValue("v", out var v))
        {
            throw new CadenaConexionInvalidaException("The connection string version (v) is missing.");
        }
        if (v != VersionActual.ToString())
        {
            throw new CadenaConexionInvalidaException($"Unsupported string version ({v}); this application understands version {VersionActual}.");
        }
        if (!parametros.TryGetValue("fp", out var fp))
        {
            throw new CadenaConexionInvalidaException("The certificate fingerprint (fp) is missing.");
        }
        if (!parametros.TryGetValue("code", out var code))
        {
            throw new CadenaConexionInvalidaException("The enrollment code (code) is missing.");
        }
        return Crear(host, puerto, fp, code);
    }

    /// <summary>Como <see cref="Analizar"/> pero sin excepción: devuelve el motivo en <paramref name="error"/>.</summary>
    public static bool TryAnalizar(string? texto, out CadenaConexion? cadena, out string? error)
    {
        try
        {
            cadena = Analizar(texto);
            error = null;
            return true;
        }
        catch (CadenaConexionInvalidaException ex)
        {
            cadena = null;
            error = ex.Message;
            return false;
        }
    }

    /// <summary>La cadena completa, con el código en claro. Solo para mostrarla al administrador del backend.</summary>
    public string Generar() => $"{Esquema}{Autoridad}?v={VersionActual}&fp={Huella}&code={Codigo}";

    /// <summary>URL base HTTPS del backend.</summary>
    public string UrlBase => $"https://{Autoridad}";

    /// <summary>Texto seguro para registros y pantallas: el código va enmascarado.</summary>
    public override string ToString() => $"{Esquema}{Autoridad}?v={VersionActual}&fp={Huella}&code=XXXX-XXXX-XXXX";

    private string Autoridad => Host.Contains(':') ? $"[{Host}]:{Puerto}" : $"{Host}:{Puerto}";

    private static (string Host, int Puerto) SepararAutoridad(string autoridad)
    {
        string host, puertoTexto;
        if (autoridad.StartsWith('['))
        {
            var fin = autoridad.IndexOf("]:", StringComparison.Ordinal);
            if (fin < 0)
            {
                throw new CadenaConexionInvalidaException("The port is missing: use [IPv6]:port.");
            }
            host = autoridad[1..fin];
            puertoTexto = autoridad[(fin + 2)..];
        }
        else
        {
            var i = autoridad.LastIndexOf(':');
            if (i < 0)
            {
                throw new CadenaConexionInvalidaException("The port is missing: use server:port.");
            }
            host = autoridad[..i];
            puertoTexto = autoridad[(i + 1)..];
        }
        if (!int.TryParse(puertoTexto, out var puerto) || puerto is < 1 or > 65535)
        {
            throw new CadenaConexionInvalidaException("The port must be a number between 1 and 65535.");
        }
        return (host, puerto);
    }

    /// <summary>Motivo por el que la huella no vale, o null si es válida (64 hex; se admiten «:», espacios y guiones).</summary>
    public static string? ErrorHuella(string? huella)
    {
        if (ValidacionTls.NormalizarHuella(huella) is not null)
        {
            return null;
        }
        var n = (huella ?? "").Count(c => c is not (':' or ' ' or '-' or '\t'));
        return n == 64
            ? "The certificate fingerprint contains non-hexadecimal characters."
            : $"The certificate fingerprint must be 64 hexadecimal characters (it has {n}).";
    }

    /// <summary>Motivo por el que el código de alta no vale (nunca lo repite), o null si tiene el formato XXXX-XXXX-XXXX.</summary>
    public static string? ErrorCodigo(string? codigo) =>
        PatronCodigo().IsMatch((codigo ?? "").Trim()) ? null : "The enrollment code must have the format XXXX-XXXX-XXXX.";
}
