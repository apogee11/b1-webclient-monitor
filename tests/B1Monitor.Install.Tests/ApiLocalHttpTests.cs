using B1Monitor.Detector.Core.Instalacion;
using B1Monitor.Detector.Tests.Support;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace B1Monitor.Install.Tests;

/// <summary>
/// La comprobación de «¿es mi detector el que responde?» de <c>install-service</c> contra servidores reales en loopback:
/// otro proceso que ocupe el puerto no debe pasar por el detector solo porque conteste a <c>/api/health</c>.
/// </summary>
public sealed class ApiLocalHttpTests
{
    private const string Token = "token-de-prueba";

    private static async Task<(WebApplication App, int Puerto)> Servidor(Action<WebApplication> rutas)
    {
        var puerto = PuertosLibres.Obtener();
        var b = WebApplication.CreateBuilder();
        b.WebHost.UseUrls($"http://127.0.0.1:{puerto}");
        b.Logging.ClearProviders();
        var app = b.Build();
        rutas(app);
        await app.StartAsync();
        return (app, puerto);
    }

    private static void ComoElDetector(WebApplication app, string nombre)
    {
        app.MapGet("/api/health", () => Results.Json(new { ok = true }));
        app.MapGet("/api/config", (HttpContext c) =>
            c.Request.Headers.Authorization == $"Bearer {Token}" ? Results.Json(new { name = nombre }) : Results.Unauthorized());
    }

    [Fact]
    public async Task ElDetectorPropio_ConTokenYNombreCorrectos_EsReconocido()
    {
        var (app, puerto) = await Servidor(a => ComoElDetector(a, "det-1"));
        await using var _ = app;

        Assert.True(await new ApiLocalHttp().ComprobarDetectorAsync(puerto, Token, "det-1", CancellationToken.None));
    }

    [Fact]
    public async Task OtroProcesoQueSoloContestaAHealth_NoSeTomaPorElDetector()
    {
        var (app, puerto) = await Servidor(a => a.MapGet("/api/health", () => Results.Ok()));
        await using var _ = app;

        Assert.False(await new ApiLocalHttp().ComprobarDetectorAsync(puerto, Token, "det-1", CancellationToken.None));
    }

    [Fact]
    public async Task UnDetectorConOtroToken_NoEsElDeEstaInstalacion()
    {
        var (app, puerto) = await Servidor(a => ComoElDetector(a, "det-1"));
        await using var _ = app;

        Assert.False(await new ApiLocalHttp().ComprobarDetectorAsync(puerto, "otro-token", "det-1", CancellationToken.None));
    }

    [Fact]
    public async Task UnDetectorConOtroNombre_NoEsElDeEstaInstalacion()
    {
        var (app, puerto) = await Servidor(a => ComoElDetector(a, "det-ajeno"));
        await using var _ = app;

        Assert.False(await new ApiLocalHttp().ComprobarDetectorAsync(puerto, Token, "det-1", CancellationToken.None));
    }

    [Fact]
    public async Task PuertoSinNadie_NoEsElDetector()
    {
        Assert.False(await new ApiLocalHttp().ComprobarDetectorAsync(PuertosLibres.Obtener(), Token, "det-1", CancellationToken.None));
    }
}
