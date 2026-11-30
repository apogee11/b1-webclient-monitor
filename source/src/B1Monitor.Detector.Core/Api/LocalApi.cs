using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using B1Monitor.Contracts;
using B1Monitor.Detector.Core.Store;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace B1Monitor.Detector.Core.Api;

public sealed class LocalApiOptions
{
    public string Host { get; set; } = "127.0.0.1";

    public int Port { get; set; } = 8901;

    public string Name { get; set; } = "detector";

    public string Token { get; set; } = "";

    public int EventsPageLimit { get; set; } = 500;

    public int ResourcesPageLimit { get; set; } = 200;

    public int ExportMaxEvents { get; set; } = 4000;

    /// <summary>Solo acepta <c>Host</c> de loopback (si se escucha fuera de loopback se desactiva con un aviso en el arranque).</summary>
    public bool EstrictoLoopback { get; set; } = true;
}

/// <summary>
/// API HTTP local de solo lectura del detector (CONTRATOS §2), pensada para depurar con curl en la propia máquina:
/// <c>/api/health</c> (sin token), <c>/api/status</c>, <c>/api/config</c>, <c>/api/events</c>, <c>/api/resources</c>,
/// <c>/api/event/&lt;id&gt;</c> y <c>/api/export</c>. Bearer en tiempo constante, <c>Cache-Control: no-store</c>.
/// </summary>
public sealed class LocalApi : IAsyncDisposable
{
    private static readonly HashSet<string> HostsLoopback = new(StringComparer.Ordinal) { "127.0.0.1", "localhost", "[::1]" };

    private readonly LocalApiOptions _opc;
    private readonly LocalStore _almacen;
    private readonly IReadOnlyDictionary<string, ServicioCatalogo> _servicios;
    private readonly Func<Dictionary<string, object?>> _estadoMotor;
    private readonly Func<Dictionary<string, object?>?> _estadoPush;
    private readonly byte[] _token;
    private WebApplication? _app;

    public LocalApi(LocalApiOptions opciones, LocalStore almacen, IReadOnlyDictionary<string, ServicioCatalogo> servicios,
        Func<Dictionary<string, object?>> estadoMotor, Func<Dictionary<string, object?>?> estadoPush)
    {
        _opc = opciones;
        _almacen = almacen;
        _servicios = servicios;
        _estadoMotor = estadoMotor;
        _estadoPush = estadoPush;
        _token = Encoding.UTF8.GetBytes(opciones.Token);
    }

    /// <summary>Puerto real en el que escucha (útil con puerto 0).</summary>
    public int Puerto { get; private set; }

    public async Task IniciarAsync()
    {
        var b = WebApplication.CreateSlimBuilder();
        b.Logging.ClearProviders();
        b.WebHost.ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            k.Listen(IPAddress.Parse(_opc.Host == "localhost" ? "127.0.0.1" : _opc.Host), _opc.Port, o => o.Protocols = HttpProtocols.Http1);
        });
        _app = b.Build();
        _app.Run(ManejarAsync);
        await _app.StartAsync().ConfigureAwait(false);
        Puerto = new Uri(_app.Urls.First()).Port;
        if (Puerto == 0)
        {
            Puerto = _opc.Port;
        }
    }

    private bool HostPermitido(HttpContext ctx)
    {
        if (!_opc.EstrictoLoopback)
        {
            return true;
        }
        var h = ctx.Request.Headers.Host.ToString();
        var host = h.StartsWith('[') ? "[::1]" : (h.Contains(':') ? h[..h.LastIndexOf(':')] : h);
        return HostsLoopback.Contains(host);
    }

    private bool TokenValido(HttpContext ctx)
    {
        var hdr = ctx.Request.Headers.Authorization.ToString();
        if (!hdr.StartsWith("Bearer ", StringComparison.Ordinal))
        {
            return false;
        }
        var recibido = Encoding.UTF8.GetBytes(hdr["Bearer ".Length..].Trim());
        return recibido.Length == _token.Length && CryptographicOperations.FixedTimeEquals(recibido, _token);
    }

    private static int ParametroEntero(HttpRequest req, string nombre, int porDefecto) =>
        req.Query.TryGetValue(nombre, out var v) && v.Count > 0 && int.TryParse(v[0], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n)
            ? n
            : porDefecto;

    private static async Task EnviarAsync(HttpContext ctx, int codigo, object? cuerpo, IDictionary<string, string>? extra = null)
    {
        using var ms = new MemoryStream();
        await using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Encoder = JsonContrato.Opciones.Encoder }))
        {
            ValorJson.Escribir(w, cuerpo);
        }
        ctx.Response.StatusCode = codigo;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        ctx.Response.ContentLength = ms.Length;
        ctx.Response.Headers.CacheControl = "no-store";
        if (extra is not null)
        {
            foreach (var (k, v) in extra)
            {
                ctx.Response.Headers[k] = v;
            }
        }
        ms.Position = 0;
        await ms.CopyToAsync(ctx.Response.Body).ConfigureAwait(false);
    }

    private static object? Carga(object? c) => c is MuestraRecursos m ? JsonSerializer.SerializeToElement(m, ContratoJsonContext.Default.MuestraRecursos) : c;

    private async Task ManejarAsync(HttpContext ctx)
    {
        if (!HttpMethods.IsGet(ctx.Request.Method))
        {
            ctx.Response.StatusCode = 501;
            return;
        }
        if (!HostPermitido(ctx))
        {
            await EnviarAsync(ctx, 403, new Dictionary<string, object?> { ["error"] = "host not allowed" }).ConfigureAwait(false);
            return;
        }
        var ruta = ctx.Request.Path.Value ?? "/";
        if (ruta != "/api/health" && !TokenValido(ctx))
        {
            await EnviarAsync(ctx, 401, new Dictionary<string, object?> { ["error"] = "invalid or missing token (Authorization: Bearer <token>)" }).ConfigureAwait(false);
            return;
        }
        switch (ruta)
        {
            case "/api/health":
                await EnviarAsync(ctx, 200, new Dictionary<string, object?> { ["ok"] = true }).ConfigureAwait(false);
                return;
            case "/api/status":
                var st = _estadoMotor();
                st["push"] = _estadoPush() ?? new Dictionary<string, object?> { ["enabled"] = false };
                await EnviarAsync(ctx, 200, st).ConfigureAwait(false);
                return;
            case "/api/config":
                await EnviarAsync(ctx, 200, new Dictionary<string, object?>
                {
                    ["name"] = string.IsNullOrEmpty(_opc.Name) ? "detector" : _opc.Name,
                    ["version"] = 1L,
                    ["services"] = JsonSerializer.SerializeToElement(new Dictionary<string, ServicioCatalogo>(_servicios), ContratoJsonContext.Default.DictionaryStringServicioCatalogo),
                }).ConfigureAwait(false);
                return;
            case "/api/events":
                var (cursor, filas) = _almacen.EventsSince(ParametroEntero(ctx.Request, "since", 0), ParametroEntero(ctx.Request, "limit", _opc.EventsPageLimit));
                await EnviarAsync(ctx, 200, new Dictionary<string, object?>
                {
                    ["cursor"] = cursor,
                    ["schema"] = SummaryKeys.Todas.Cast<object?>().ToList(),
                    ["events"] = filas.Cast<object?>().ToList(),
                }).ConfigureAwait(false);
                return;
            case "/api/resources":
                var (c2, muestras) = _almacen.ResourcesSince(ParametroEntero(ctx.Request, "since", 0), ParametroEntero(ctx.Request, "limit", _opc.ResourcesPageLimit));
                await EnviarAsync(ctx, 200, new Dictionary<string, object?>
                {
                    ["cursor"] = c2,
                    ["resources"] = muestras.Select(Carga).ToList(),
                }).ConfigureAwait(false);
                return;
            case "/api/export":
                var todos = _almacen.ExportAll(_opc.ExportMaxEvents > 0 ? _opc.ExportMaxEvents : 4000);
                await EnviarAsync(ctx, 200, todos, new Dictionary<string, string> { ["Content-Disposition"] = "attachment; filename=\"detector-export.json\"" })
                    .ConfigureAwait(false);
                return;
        }
        if (ruta.StartsWith("/api/event/", StringComparison.Ordinal))
        {
            if (!long.TryParse(ruta[(ruta.LastIndexOf('/') + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var id))
            {
                await EnviarAsync(ctx, 404, new Dictionary<string, object?> { ["error"] = "id invalido" }).ConfigureAwait(false);
                return;
            }
            var ev = _almacen.Get(id);
            if (ev is null)
            {
                await EnviarAsync(ctx, 404, new Dictionary<string, object?> { ["error"] = "event not found (no longer in the store)" }).ConfigureAwait(false);
            }
            else
            {
                await EnviarAsync(ctx, 200, ev).ConfigureAwait(false);
            }
            return;
        }
        await EnviarAsync(ctx, 404, new Dictionary<string, object?> { ["error"] = "not found" }).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.StopAsync().ConfigureAwait(false);
            await _app.DisposeAsync().ConfigureAwait(false);
        }
    }
}
