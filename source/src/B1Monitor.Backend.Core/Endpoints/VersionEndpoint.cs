using System.Reflection;
using B1Monitor.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace B1Monitor.Backend.Core.Endpoints;

/// <summary>Identidad TLS pública del servidor (huella y caducidad del certificado servido). Sin secretos.</summary>
public interface IHuellaServidor
{
    string HuellaSha256 { get; }

    DateTimeOffset NotAfter { get; }
}

public sealed record HuellaServidor(string HuellaSha256, DateTimeOffset NotAfter) : IHuellaServidor;

public static class VersionEndpoint
{
    /// <summary>Versión del ensamblado del backend sin el sufijo «+commit».</summary>
    public static string VersionBackend()
    {
        var ensamblado = typeof(VersionEndpoint).Assembly;
        var texto = ensamblado.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                    ?? ensamblado.GetName().Version?.ToString() ?? "0.0.0";
        var mas = texto.IndexOf('+');
        return mas >= 0 ? texto[..mas] : texto;
    }

    /// <summary>
    /// <c>GET /api/version</c> -> <c>{version, contract, name, tls:{fingerprint_sha256, not_after}}</c>. Requiere un
    /// <see cref="IHuellaServidor"/> registrado en el contenedor de servicios.
    /// </summary>
    public static RouteHandlerBuilder MapVersion(this IEndpointRouteBuilder rutas) =>
        rutas.MapGet("/api/version", (IHuellaServidor huella) => Results.Json(new Dictionary<string, object>
        {
            ["version"] = VersionBackend(),
            ["contract"] = ContratoVersion.Actual,
            ["name"] = Environment.MachineName,
            ["tls"] = new Dictionary<string, object>
            {
                ["fingerprint_sha256"] = huella.HuellaSha256,
                ["not_after"] = huella.NotAfter.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ"),
            },
        }));
}
