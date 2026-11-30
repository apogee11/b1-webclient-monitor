using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace B1Monitor.Detector.Tests.Support;

public sealed record PeticionRecibida(string Metodo, string Ruta, IReadOnlyDictionary<string, string> Cabeceras, byte[] Cuerpo)
{
    public JsonElement Json() => JsonDocument.Parse(Cuerpo).RootElement.Clone();

    public string? Cabecera(string nombre) => Cabeceras.TryGetValue(nombre, out var v) ? v : null;
}

/// <summary>Receptor de <c>POST /api/ingest</c> en proceso (Kestrel, puerto 18900-18999) para probar el pusher.</summary>
public sealed class ReceptorIngest : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly List<PeticionRecibida> _recibidas = new();

    public int Puerto { get; }

    public int Estado { get; set; } = 200;

    public string Url { get; }

    public bool Https { get; }

    public IReadOnlyList<PeticionRecibida> Recibidas
    {
        get
        {
            lock (_recibidas)
            {
                return _recibidas.ToList();
            }
        }
    }

    public PeticionRecibida Ultima => Recibidas[^1];

    public ReceptorIngest(X509Certificate2? certificado = null)
    {
        Puerto = PuertosLibres.Obtener();
        Https = certificado is not null;
        Url = $"{(Https ? "https" : "http")}://127.0.0.1:{Puerto}/api/ingest";
        var b = WebApplication.CreateSlimBuilder();
        b.Logging.ClearProviders();
        b.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, Puerto, o =>
        {
            o.Protocols = HttpProtocols.Http1;
            if (certificado is not null)
            {
                o.UseHttps(certificado);
            }
        }));
        _app = b.Build();
        _app.MapPost("/api/ingest", async (HttpContext ctx) =>
        {
            using var ms = new MemoryStream();
            await ctx.Request.Body.CopyToAsync(ms);
            var cab = ctx.Request.Headers.ToDictionary(h => h.Key.ToLowerInvariant(), h => h.Value.ToString());
            lock (_recibidas)
            {
                _recibidas.Add(new PeticionRecibida("POST", ctx.Request.Path, cab, ms.ToArray()));
            }
            ctx.Response.StatusCode = Estado;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync("{\"ok\":true,\"received\":0,\"res_received\":0}");
        });
        _app.StartAsync().GetAwaiter().GetResult();
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
