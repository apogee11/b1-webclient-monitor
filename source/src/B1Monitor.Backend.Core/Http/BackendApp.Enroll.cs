using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using B1Monitor.Backend.Core.Endpoints;
using B1Monitor.Backend.Core.Enrollment;
using B1Monitor.Common.Conexion;
using B1Monitor.Contracts;
using Microsoft.AspNetCore.Http;

namespace B1Monitor.Backend.Core.Http;

/// <summary>Altas de detectores (ADR 0006), versión del servidor y revocación.</summary>
public sealed partial class BackendApp
{
    private const long MaxCuerpoAlta = 64 * 1024;
    private static readonly Regex NombreValido = new("^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private readonly ConcurrentDictionary<string, string> _versionesDetector = new(StringComparer.Ordinal);

    internal string? VersionDe(string nombre) =>
        _versionesDetector.TryGetValue(nombre, out var v) ? v : Altas.Detectores().FirstOrDefault(d => d.Nombre == nombre)?.Version;

    private static bool EsLoopback(HttpContext ctx) =>
        ctx.Connection.RemoteIpAddress is { } ip && System.Net.IPAddress.IsLoopback(ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip);

    private static string IpCliente(HttpContext ctx) => ctx.Connection.RemoteIpAddress?.ToString() ?? "?";

    /// <summary>Reglas de cambio de estado desde la propia máquina: IP de origen loopback, <c>Host</c> loopback y <c>X-Monitor: 1</c>.</summary>
    private bool EsLocalConAutorizacion(HttpContext ctx) =>
        EsLoopback(ctx) && HostOkSiempre(ctx) && ctx.Request.Headers["X-Monitor"].ToString() == "1";

    private static bool HostOkSiempre(HttpContext ctx)
    {
        var h = ctx.Request.Headers.Host.ToString();
        var nombre = h.StartsWith('[') ? "[::1]" : h.Contains(':') ? h[..h.LastIndexOf(':')] : h;
        return LoopbackHosts.Contains(nombre);
    }

    /// <summary><c>GET /api/version</c>: versión, contrato, nombre del equipo y huella del certificado servido.</summary>
    private Dictionary<string, object?> CuerpoVersion() => new()
    {
        ["version"] = VersionEndpoint.VersionBackend(),
        ["contract"] = ContratoVersion.Actual,
        ["name"] = Environment.MachineName,
        ["tls"] = new Dictionary<string, object?>
        {
            ["fingerprint_sha256"] = Huella,
            ["not_after"] = Opciones.Certificado is { } c ? c.NotAfter.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture) : null,
        },
    };

    private async Task<JsonElement?> LeerJsonObjeto(HttpContext ctx)
    {
        try
        {
            var raw = await LeerCuerpo(ctx, MaxCuerpoAlta, hastaFin: true);
            if (raw is null)
            {
                return null;
            }
            var raiz = raw.Length == 0 ? JsonDocument.Parse("{}").RootElement.Clone() : JsonDocument.Parse(raw).RootElement.Clone();
            return raiz.ValueKind == JsonValueKind.Object ? raiz : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Texto(JsonElement o, string clave) =>
        o.TryGetProperty(clave, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>Si la IP está bloqueada responde 429 con <c>Retry-After</c> y devuelve true.</summary>
    private async Task<bool> Bloqueada(HttpContext ctx)
    {
        if (Limitador.Bloqueo(IpCliente(ctx)) is not { } espera)
        {
            return false;
        }
        await Enviar(ctx, 429, Error("too many attempts; wait before trying again"),
            extra: new Dictionary<string, string> { ["Retry-After"] = espera.ToString(System.Globalization.CultureInfo.InvariantCulture) });
        return true;
    }

    private async Task FalloDeCodigo(HttpContext ctx)
    {
        Limitador.RegistrarFallo(IpCliente(ctx));
        if (Opciones.RetardoFalloAltaMs > 0)
        {
            await Task.Delay(Opciones.RetardoFalloAltaMs);
        }
        await Enviar(ctx, 401, Error("enrollment code invalid, expired or already used"));
    }

    /// <summary><c>POST /api/enroll</c>: canjea el código y devuelve el token del detector (una sola vez).</summary>
    private async Task Enroll(HttpContext ctx)
    {
        if (await Bloqueada(ctx))
        {
            return;
        }
        if (await LeerJsonObjeto(ctx) is not { } cuerpo)
        {
            await Enviar(ctx, 400, Error("invalid JSON"));
            return;
        }
        var nombre = Texto(cuerpo, "name")?.Trim();
        if (nombre is null || !NombreValido.IsMatch(nombre))
        {
            await Enviar(ctx, 400, Error("invalid detector name (1-64 letters, digits, dot, hyphen or underscore)"));
            return;
        }
        var version = Texto(cuerpo, "version");
        if (version is { Length: > 32 })
        {
            version = version[..32];
        }
        var canje = Altas.Canjear(Texto(cuerpo, "code"), nombre, version, IpCliente(ctx));
        switch (canje.Resultado)
        {
            case ResultadoCanje.CodigoInvalido:
                await FalloDeCodigo(ctx);
                return;
            case ResultadoCanje.NombreEnUso:
                await Enviar(ctx, 409, Error("a detector with that name already exists"));
                return;
        }
        Registro.Recargar();
        var esquema = ctx.Request.IsHttps ? "https" : "http";
        await Enviar(ctx, 200, new Dictionary<string, object?>
        {
            ["name"] = canje.Nombre,
            ["token"] = canje.Token,
            ["ingest_url"] = $"{esquema}://{ctx.Request.Host}/api/ingest",
        });
    }

    /// <summary><c>POST /api/enroll/check</c>: ¿vale el código? No lo consume.</summary>
    private async Task EnrollCheck(HttpContext ctx)
    {
        if (await Bloqueada(ctx))
        {
            return;
        }
        if (await LeerJsonObjeto(ctx) is not { } cuerpo)
        {
            await Enviar(ctx, 400, Error("invalid JSON"));
            return;
        }
        if (!Altas.CodigoValido(Texto(cuerpo, "code")))
        {
            await FalloDeCodigo(ctx);
            return;
        }
        await Enviar(ctx, 200, new Dictionary<string, object?> { ["valid"] = true });
    }

    /// <summary><c>POST /api/enroll/codes</c>: crea un código de alta (solo desde la propia máquina).</summary>
    private async Task EnrollCodigos(HttpContext ctx)
    {
        if (!EsLocalConAutorizacion(ctx))
        {
            await Enviar(ctx, 403, Error("forbidden"));
            return;
        }
        if (await LeerJsonObjeto(ctx) is not { } cuerpo)
        {
            await Enviar(ctx, 400, Error("invalid JSON"));
            return;
        }
        TimeSpan? ttl = null;
        if (cuerpo.TryGetProperty("ttl_seconds", out var t) && t.ValueKind != JsonValueKind.Null)
        {
            if (t.ValueKind != JsonValueKind.Number || !t.TryGetDouble(out var seg))
            {
                await Enviar(ctx, 400, Error("ttl_seconds must be numeric"));
                return;
            }
            if (!double.IsFinite(seg) || seg < 0 || seg > 10 * 365 * 86400.0)
            {
                await Enviar(ctx, 400, Error("ttl_seconds out of range"));
                return;
            }
            ttl = TimeSpan.FromSeconds(seg);
        }
        var etiqueta = Texto(cuerpo, "label");
        var reemplazar = cuerpo.TryGetProperty("replace", out var r) && r.ValueKind == JsonValueKind.True;
        CodigoCreado creado;
        try
        {
            creado = Altas.CrearCodigo(ttl, etiqueta, "api", reemplazar);
        }
        catch (ArgumentOutOfRangeException e)
        {
            await Enviar(ctx, 400, Error(e.Message.Split('\n')[0]));
            return;
        }
        string? cadena = null;
        if (Huella is not null)
        {
            cadena = CadenaConexion.Crear(Opciones.PublicHost ?? Environment.MachineName, Puerto, Huella, creado.Codigo).Generar();
        }
        await Enviar(ctx, 200, new Dictionary<string, object?>
        {
            ["code"] = creado.Codigo,
            ["expires_at"] = creado.ExpiraEn,
            ["label"] = creado.Etiqueta,
            ["connection_string"] = cadena,
        });
    }

    /// <summary><c>DELETE /api/detectors/{name}</c>: revoca el alta de un detector (su token deja de valer).</summary>
    private async Task Delete(HttpContext ctx)
    {
        var path = Camino(ctx);
        if (!path.StartsWith("/api/detectors/", StringComparison.Ordinal))
        {
            await Enviar(ctx, 501, Error("method not supported"));
            return;
        }
        if (!EsLocalConAutorizacion(ctx))
        {
            await Enviar(ctx, 403, Error("forbidden"));
            return;
        }
        var nombre = Uri.UnescapeDataString(path["/api/detectors/".Length..]);
        if (!Altas.Revocar(nombre, IpCliente(ctx)))
        {
            await Enviar(ctx, 404, Error("detector not found in the enrollment table (those from topology.json are removed by editing the file)"));
            return;
        }
        Registro.Recargar();
        _versionesDetector.TryRemove(nombre, out _);
        await Enviar(ctx, 200, new Dictionary<string, object?> { ["ok"] = true });
    }

    /// <summary>Cabecera <c>X-Monitor-Contract</c> del detector: se acepta el contrato actual y el anterior (N y N-1).</summary>
    private static bool ContratoSoportado(HttpContext ctx)
    {
        var h = ctx.Request.Headers["X-Monitor-Contract"].ToString();
        return h.Length == 0 || (int.TryParse(h, out var v) && v <= ContratoVersion.Actual);
    }
}
