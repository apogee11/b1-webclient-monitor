using B1Monitor.Backend.Core.OpenApi;
using Microsoft.AspNetCore.Http;

namespace B1Monitor.Backend.Core.Http;

/// <summary>Documentación de la API: <c>/api/docs</c> (visor), <c>/api/docs/openapi.json</c> y <c>/api/docs/assets/&lt;fichero&gt;</c>.</summary>
public sealed partial class BackendApp
{
    private const string PrefijoAssets = "/api/docs/assets/";

    private Task Docs(HttpContext ctx, string path)
    {
        if (path.TrimEnd('/') == "/api/docs")
        {
            return Enviar(ctx, 200, OpenApiVisor.Html, "text/html");
        }
        if (path == "/api/docs/openapi.json")
        {
            return Enviar(ctx, 200, OpenApiDocumento.Json());
        }
        if (path.StartsWith(PrefijoAssets, StringComparison.Ordinal))
        {
            var nombre = path[PrefijoAssets.Length..];
            if (OpenApiVisor.TryAsset(nombre, out var bytes, out var tipo))
            {
                return Enviar(ctx, 200, bytes, tipo);
            }
        }
        return Enviar(ctx, 404, Error("not found"));
    }
}
