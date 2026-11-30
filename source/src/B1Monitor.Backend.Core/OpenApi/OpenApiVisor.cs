using System.Reflection;

namespace B1Monitor.Backend.Core.OpenApi;

/// <summary>Visor Swagger UI embebido: HTML mínimo y recursos con lista blanca de nombres (nada de rutas libres).</summary>
public static class OpenApiVisor
{
    private static readonly Dictionary<string, string> Permitidos = new(StringComparer.Ordinal)
    {
        ["swagger-ui-bundle.js"] = "application/javascript",
        ["swagger-ui.css"] = "text/css",
        ["swagger-init.js"] = "application/javascript",
        ["LICENCIA-swagger-ui.txt"] = "text/plain",
    };

    private static readonly Dictionary<string, byte[]> Cache = new(StringComparer.Ordinal);
    private static readonly object Cerrojo = new();

    /// <summary>Nombres servidos por <c>/api/docs/assets/&lt;fichero&gt;</c>.</summary>
    public static IReadOnlyCollection<string> Nombres => Permitidos.Keys;

    /// <summary>Página de <c>/api/docs</c>: sin scripts ni estilos externos.</summary>
    public const string Html = """
        <!doctype html>
        <html lang="es">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <title>Seidor B1 Web Client Monitor – API</title>
        <link rel="stylesheet" href="/api/docs/assets/swagger-ui.css">
        </head>
        <body>
        <div id="swagger-ui"></div>
        <script src="/api/docs/assets/swagger-ui-bundle.js"></script>
        <script src="/api/docs/assets/swagger-init.js"></script>
        </body>
        </html>
        """;

    /// <summary>Devuelve el recurso si el nombre está en la lista blanca.</summary>
    public static bool TryAsset(string nombre, out byte[] contenido, out string tipo)
    {
        contenido = [];
        if (!Permitidos.TryGetValue(nombre, out tipo!))
        {
            tipo = "";
            return false;
        }
        lock (Cerrojo)
        {
            if (!Cache.TryGetValue(nombre, out var b))
            {
                using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("OpenApi.Assets." + nombre);
                if (s is null)
                {
                    return false;
                }
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                b = ms.ToArray();
                Cache[nombre] = b;
            }
            contenido = b;
        }
        return true;
    }
}
