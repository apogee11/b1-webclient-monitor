using System.Text;
using System.Text.Json;
using B1Monitor.Backend.Core.Avisos;
using B1Monitor.Backend.Core.Store;
using B1Monitor.Contracts;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.StaticFiles;

namespace B1Monitor.Backend.Core.Http;

/// <summary>Router de la API pública: mismas rutas, parámetros, códigos y cuerpos de error que <c>server.py</c>.</summary>
public sealed partial class BackendApp
{
    private static readonly HashSet<string> LoopbackHosts = new(StringComparer.Ordinal) { "127.0.0.1", "localhost", "[::1]" };
    private static readonly HashSet<string> RutasSpa = new(StringComparer.Ordinal) { "/", "/traffic", "/resources" };
    private static readonly FileExtensionContentTypeProvider Tipos = new();
    private const int PuertoUiDesarrollo = 8908;

    private bool Estricto => Opciones.EscuchaEnLoopback;

    private async Task Despachar(HttpContext ctx)
    {
        try
        {
            switch (ctx.Request.Method)
            {
                case "GET":
                    await Get(ctx);
                    break;
                case "PUT":
                    await Put(ctx);
                    break;
                case "POST":
                    await Post(ctx);
                    break;
                case "DELETE":
                    await Delete(ctx);
                    break;
                case "OPTIONS":
                    await Options(ctx);
                    break;
                default:
                    await Enviar(ctx, 501, new Dictionary<string, object?> { ["error"] = "method not supported" });
                    break;
            }
        }
        catch (BadHttpRequestException e) // p. ej. cuerpo mayor que el límite de Kestrel (413)
        {
            if (!ctx.Response.HasStarted)
            {
                await Enviar(ctx, e.StatusCode, Error(e.StatusCode == 413 ? "body too large" : "invalid request"));
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ConnectionResetException)
        {
            // el cliente cortó (SSE, preflight...): no es un error del servidor
        }
        catch (Exception e)
        {
            Log($"api: unhandled error in {ctx.Request.Method} {ctx.Request.Path}: {e.GetType().Name}");
            if (!ctx.Response.HasStarted)
            {
                await Enviar(ctx, 500, Error(e));
            }
        }
    }

    // ------------------------------------------------------------------ utilidades
    internal static Dictionary<string, object?> Error(string mensaje) => new() { ["error"] = mensaje };

    private static Dictionary<string, object?> Error(Exception e) => Error($"{e.GetType().Name}: {e.Message}");

    private bool HostOk(HttpContext ctx)
    {
        if (!Estricto)
        {
            return true;
        }
        var h = ctx.Request.Headers.Host.ToString();
        var nombre = h.StartsWith('[') ? "[::1]" : h.Contains(':') ? h[..h.LastIndexOf(':')] : h;
        return LoopbackHosts.Contains(nombre);
    }

    private bool OrigenOk(string? origen)
    {
        if (string.IsNullOrEmpty(origen))
        {
            return false;
        }
        if (origen is "http://127.0.0.1:8908" or "http://localhost:8908")
        {
            return true;
        }
        if (Estricto || !Uri.TryCreate(origen, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https") || string.IsNullOrEmpty(u.Host))
        {
            return false;
        }
        return u.Port is PuertoUiDesarrollo or 80;
    }

    private void CabecerasCors(HttpContext ctx)
    {
        var origen = ctx.Request.Headers.Origin.ToString();
        if (OrigenOk(origen))
        {
            var h = ctx.Response.Headers;
            h["Access-Control-Allow-Origin"] = origen;
            h["Access-Control-Allow-Credentials"] = "false";
            h["Access-Control-Allow-Headers"] = "*";
            h["Access-Control-Allow-Methods"] = "GET, PUT, POST, OPTIONS";
        }
    }

    internal async Task Enviar(HttpContext ctx, int codigo, object? cuerpo, string tipo = "application/json",
        IReadOnlyDictionary<string, string>? extra = null)
    {
        var bytes = cuerpo switch
        {
            byte[] b => b,
            string s => Encoding.UTF8.GetBytes(s),
            _ => Encoding.UTF8.GetBytes(JsonPython.Codificar(cuerpo)),
        };
        var r = ctx.Response;
        r.StatusCode = codigo;
        r.ContentType = tipo + (tipo.StartsWith("text", StringComparison.Ordinal) || tipo.Contains("json", StringComparison.Ordinal) ? "; charset=utf-8" : "");
        r.ContentLength = bytes.Length;
        r.Headers.CacheControl = "no-store";
        CabecerasCors(ctx);
        if (extra is not null)
        {
            foreach (var kv in extra)
            {
                r.Headers[kv.Key] = kv.Value;
            }
        }
        await r.Body.WriteAsync(bytes);
    }

    private static string Camino(HttpContext ctx) => ctx.Request.Path.Value ?? "/";

    /// <summary>Lee el cuerpo anunciado por Content-Length; con <paramref name="hastaFin"/> también el que llega troceado (sin longitud), con tope <paramref name="max"/>.</summary>
    private async Task<byte[]?> LeerCuerpo(HttpContext ctx, long max, bool hastaFin = false)
    {
        if (hastaFin && ctx.Request.ContentLength is null)
        {
            using var ms = new MemoryStream();
            var tmp = new byte[8192];
            int n;
            while ((n = await ctx.Request.Body.ReadAsync(tmp, ctx.RequestAborted)) > 0)
            {
                if (ms.Length + n > max)
                {
                    return null;
                }
                ms.Write(tmp, 0, n);
            }
            return ms.ToArray();
        }
        var largo = ctx.Request.ContentLength ?? 0;
        if (largo <= 0)
        {
            return [];
        }
        if (largo > max)
        {
            return null;
        }
        var buf = new byte[largo];
        var leido = 0;
        while (leido < largo)
        {
            var n = await ctx.Request.Body.ReadAsync(buf.AsMemory(leido, (int)(largo - leido)), ctx.RequestAborted);
            if (n == 0)
            {
                break;
            }
            leido += n;
        }
        return buf.AsSpan(0, leido).ToArray();
    }

    // ------------------------------------------------------------------ OPTIONS / GET
    private async Task Options(HttpContext ctx)
    {
        if (!HostOk(ctx))
        {
            await Enviar(ctx, 403, Error("host not allowed"));
            return;
        }
        ctx.Response.StatusCode = 204;
        CabecerasCors(ctx);
        ctx.Response.ContentLength = 0;
    }

    private async Task Get(HttpContext ctx)
    {
        if (!HostOk(ctx))
        {
            await Enviar(ctx, 403, Error("host not allowed"));
            return;
        }
        var path = Camino(ctx);
        var qs = new ConsultaQs(ctx.Request.QueryString.Value);
        switch (path)
        {
            case "/api/stream" or "/api/stream/full":
                await Sse(ctx);
                return;
            case "/api/status":
                await Enviar(ctx, 200, Estado());
                return;
            case "/api/version":
                await Enviar(ctx, 200, CuerpoVersion());
                return;
            case "/api/detectors":
                await Enviar(ctx, 200, new Dictionary<string, object?> { ["detectors"] = SaludDetectores() });
                return;
            case "/api/settings":
                await Guardado(ctx, () => Task.FromResult<(int, object?)>((200, VistaAjustes())));
                return;
            case "/api/alerts":
                await Enviar(ctx, 200, Alertas.Vista());
                return;
            case "/api/series" or "/api/events/window" or "/api/resources/at" or "/api/resources/range"
                or "/api/resources/chart" or "/api/availability":
                await Guardado(ctx, () => Task.FromResult<(int, object?)>((200, Historia(path, qs))));
                return;
            case "/api/export":
                var evs = Agregador.ExportAll(Opciones.ExportMaxEvents > 0 ? Opciones.ExportMaxEvents : 4000);
                await Enviar(ctx, 200, evs.Select(e => (object?)e).ToList(),
                    extra: new Dictionary<string, string> { ["Content-Disposition"] = "attachment; filename=\"b1monitor-export.json\"" });
                return;
            case "/api/events":
                await Guardado(ctx, () => Task.FromResult<(int, object?)>((200, ConsultaEventos(qs))));
                return;
            case "/api/timeline":
                await Guardado(ctx, () => Task.FromResult<(int, object?)>((200, Store.TimelineBuckets(
                    qs.Float("from_ts"), qs.Float("to_ts"), (int?)qs.Int("resolution", 60)))));
                return;
            case "/api/config":
                await Enviar(ctx, 200, new Dictionary<string, object?> { ["services"] = ServiciosUnidos(), ["detectors"] = Registro.Nombres() });
                return;
            case "/api/sessions":
                await Guardado(ctx, () => Task.FromResult<(int, object?)>((200, Agregador.SessionsSnapshot(qs.Float("at")))));
                return;
        }
        if (path == "/api/docs" || path.StartsWith("/api/docs/", StringComparison.Ordinal))
        {
            await Docs(ctx, path);
            return;
        }
        if (path.StartsWith("/api/event/", StringComparison.Ordinal))
        {
            Evento? ev = null;
            if (long.TryParse(path[(path.LastIndexOf('/') + 1)..], out var id))
            {
                ev = Agregador.Get(id);
            }
            await Enviar(ctx, ev is not null ? 200 : 404, ev is not null ? ev : Error("event not found (no longer in the store)"));
            return;
        }
        var ruta = path.TrimEnd('/');
        if (ruta.Length == 0)
        {
            ruta = "/";
        }
        var dist = Opciones.UiDist;
        if (RutasSpa.Contains(ruta))
        {
            var idx = dist is null ? null : Path.Combine(dist, "index.html");
            if (idx is not null && File.Exists(idx))
            {
                await Enviar(ctx, 200, await File.ReadAllBytesAsync(idx), "text/html");
                return;
            }
            await Enviar(ctx, 200, new Dictionary<string, object?> { ["error"] = "UI not built", ["message"] = "run npm run build or npm start" });
            return;
        }
        if (dist is not null && Directory.Exists(dist))
        {
            var raiz = Path.GetFullPath(dist).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var fp = Path.GetFullPath(Path.Combine(raiz, Uri.UnescapeDataString(path.TrimStart('/')).Replace('/', Path.DirectorySeparatorChar)));
            if (fp.StartsWith(raiz, StringComparison.OrdinalIgnoreCase) && File.Exists(fp))
            {
                if (!Tipos.TryGetContentType(fp, out var tipo))
                {
                    tipo = "application/octet-stream";
                }
                await Enviar(ctx, 200, await File.ReadAllBytesAsync(fp), tipo);
                return;
            }
        }
        await Enviar(ctx, 404, Error("not found"));
    }

    /// <summary>Convierte las excepciones de validación en 400 y el resto en 500, como <c>_api_guard</c>.</summary>
    private async Task Guardado(HttpContext ctx, Func<Task<(int Codigo, object? Cuerpo)>> f)
    {
        try
        {
            var (codigo, cuerpo) = await f();
            await Enviar(ctx, codigo, cuerpo);
        }
        catch (Exception e) when (e is ConsultaInvalidaException or AjusteInvalidoException or AvisoInvalidoException)
        {
            await Enviar(ctx, 400, Error(e.Message));
        }
        catch (Exception e) when (e is not (IOException or OperationCanceledException))
        {
            await Enviar(ctx, 500, Error(e));
        }
    }

    // ------------------------------------------------------------------ vistas
    private Dictionary<string, object?> Estado()
    {
        var ing = Agregador.IngestStats();
        var salud = SaludDetectores();
        return new Dictionary<string, object?>
        {
            ["packets"] = ing.Values.Sum(s => s.Events),
            ["flows"] = 0L,
            ["stored"] = (long)Agregador.RingCount,
            ["total_events"] = Agregador.Total,
            ["ring_mb"] = RedondeoPython.Redondear(Agregador.RingBytes / 1048576.0, 1),
            ["gaps"] = 0L,
            ["errors"] = (long)salud.Count(d => !(bool)d["up"]!),
            ["last_error"] = null,
            ["sockets"] = new List<object?>(),
            ["uptime"] = (long)Math.Round(Reloj() - Inicio, MidpointRounding.ToEven),
            ["started"] = Inicio,
            ["ingest"] = ing.ToDictionary(kv => kv.Key, kv => (object?)new Dictionary<string, object?>
            {
                ["events"] = kv.Value.Events,
                ["last_seen"] = kv.Value.LastSeen,
            }),
            ["detectors"] = salud,
            ["store"] = Store.Stats(),
        };
    }

    /// <summary>Dónde guarda el backend sus datos (solo lectura: se fijan al instalar, ver docs/adr/0005) y el espacio libre del disco.</summary>
    private Dictionary<string, object?> Ubicaciones()
    {
        var bd = Path.GetFullPath(Opciones.StorePath);
        double? libre = null;
        try
        {
            libre = Math.Round(new DriveInfo(Path.GetPathRoot(bd)!).AvailableFreeSpace / 1048576.0, 0);
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException)
        {
            // unidad de red u otra sin datos: se deja null
        }
        return new Dictionary<string, object?> { ["store_path"] = bd, ["data_dir"] = Path.GetDirectoryName(bd), ["free_disk_mb"] = libre };
    }

    internal Dictionary<string, object?> VistaAjustes()
    {
        var salida = Settings.ComoDiccionario();
        var st = Store.Stats();
        salida["purge"] = st["purge"];
        salida["db_mb"] = st["db_mb"];
        salida["file_mb"] = st["file_mb"];
        salida["events_est"] = st["events_est"];
        salida["retention_from"] = st["retention_from"];
        salida["used_mb"] = Math.Round(Store.UsedMb(), 1); // lo que se compara con max_db_mb: BD en uso + WAL
        salida["locations"] = Ubicaciones();
        return salida;
    }

    private Dictionary<string, object?> AplicarAjustes(JsonElement parcial)
    {
        var antes = Settings.ComoDiccionario();
        Settings.Actualizar(parcial);
        var nuevo = Settings.ComoDiccionario();
        Store.SetRetention(Settings.RetentionSeconds);
        Store.MaxDbMb = (int)Math.Min(Settings.MaxDbMb, int.MaxValue);
        Store.SetPushInterval(Settings.PushIntervalSeconds);
        if (Settings.RetentionSeconds < (long)antes["retention_seconds"]!)
        {
            Purga.Solicitar("retention_lowered");
        }
        else if (new[] { "retention_seconds", "purge_interval_seconds", "max_db_mb" }.Any(k => !Equals(antes[k], nuevo[k])))
        {
            Purga.Solicitar("auto");
        }
        return VistaAjustes();
    }

    private object? Historia(string path, ConsultaQs qs)
    {
        var flt = Filters.DesdeQs(qs.Todos());
        var ahora = Reloj();
        switch (path)
        {
            case "/api/series":
                var hasta = qs.Float("to");
                var desde = qs.Float("from", qs.Float("from_ts")) ?? ((hasta ?? ahora) - 900);
                return Store.Series(desde, hasta, (int?)qs.Int("max_points", 600), qs.Str("res", "auto"), flt, qs.Float("since"), ahora,
                    qs.Str("lat", "0") is "1" or "true");
            case "/api/events/window":
                var dir = qs.Str("dir", "back")!;
                if (dir is not ("back" or "fwd"))
                {
                    throw new ConsultaInvalidaException("dir debe ser back|fwd");
                }
                var wt = qs.Str("total");
                return Store.Window(qs.Float("ts"), dir, qs.Str("after"), (int?)qs.Int("limit", 50), qs.Float("from_ts"),
                    qs.Float("to_ts"), flt, Opciones.ScanBudgetSeconds > 0 ? Opciones.ScanBudgetSeconds : 0.4,
                    wt is null ? null : wt is "1" or "true", qs.Str("cols", "full")!, ahora);
            case "/api/resources/at":
                var ts = qs.Float("ts") ?? throw new ConsultaInvalidaException("missing ts");
                return Store.ResourcesAt(ts, qs.Str("detector"), ahora);
            case "/api/resources/chart":
                var (cf, ct) = DesdeHasta(qs);
                return Store.ResourcesChart(cf, ct, (int)(qs.Int("max_points", 300) ?? 300), qs.Str("detector"), ahora);
            case "/api/availability":
                var (af, at) = DesdeHasta(qs);
                return Store.AvailRange(af, at, ahora);
            case "/api/resources/range":
                var (rf, rt) = DesdeHasta(qs);
                return Store.ResourcesRange(rf, rt, (int)(qs.Int("max_points", 150) ?? 150), qs.Str("detector"), ahora);
            default:
                return Error("not found");
        }
    }

    private static (double From, double To) DesdeHasta(ConsultaQs qs)
    {
        var f = qs.Float("from");
        var t = qs.Float("to");
        if (f is null || t is null)
        {
            throw new ConsultaInvalidaException("missing from/to");
        }
        return (f.Value, t.Value);
    }

    private object? ConsultaEventos(ConsultaQs qs) => Store.QueryRange(qs.Float("from_ts"), qs.Float("to_ts"), qs.Str("service"),
        qs.Int("status"), qs.Str("kind"), (int?)qs.Int("page", 1), (int?)qs.Int("page_size", 50), qs.Str("order", "asc"));

    // ------------------------------------------------------------------ PUT / POST
    private async Task Put(HttpContext ctx)
    {
        if (!HostOk(ctx) || ctx.Request.Headers["X-Monitor"].ToString() != "1")
        {
            await Enviar(ctx, 403, Error("forbidden"));
            return;
        }
        if (Camino(ctx) == "/api/settings")
        {
            await PutAjustes(ctx);
            return;
        }
        if (Camino(ctx) is "/api/alerts/recipients" or "/api/alerts/smtp")
        {
            await PutAvisos(ctx, Camino(ctx).EndsWith("smtp", StringComparison.Ordinal));
            return;
        }
        await Enviar(ctx, 404, Error("not found"));
    }

    /// <summary>
    /// <c>/api/alerts/recipients</c>: guarda destinatarios (con su casilla «recovery» cada uno). <c>/api/alerts/smtp</c> <c>{smtp:{…}, test_to}</c>: envía un correo de
    /// prueba y SOLO guarda si el envío funciona (si no, 422 y nada cambia).
    /// </summary>
    private async Task PutAvisos(HttpContext ctx, bool smtp)
    {
        JsonElement cuerpo;
        try
        {
            var raw = await LeerCuerpo(ctx, 65536) ?? [];
            cuerpo = JsonDocument.Parse(raw.Length == 0 ? "{}"u8.ToArray() : raw).RootElement.Clone();
        }
        catch (JsonException)
        {
            await Enviar(ctx, 400, Error("invalid JSON"));
            return;
        }
        await Guardado(ctx, async () =>
        {
            if (!smtp)
            {
                var (altas, bajas) = Alertas.GuardarDestinatarios(cuerpo);
                // Aviso al interesado, sin bloquear ni fallar el guardado si el correo no sale.
                if (Alertas.Smtp is { } cfg)
                {
                    foreach (var d in altas)
                    {
                        var tipos = string.Join(" and ", new[] { d.Downtime ? "service downtime" : null, d.HighUsage ? "high resource usage" : null }.Where(x => x is not null));
                        await Avisar(cfg, d.Email, $"[{Settings.CentralServerName}] You were added as an alert recipient",
                            $"You have been added as a recipient of {Settings.CentralServerName} alerts" + (tipos.Length > 0 ? $" and will receive emails about {tipos}." : ". No alert types are selected yet, so you will not receive anything for now."));
                    }
                    foreach (var e in bajas)
                    {
                        await Avisar(cfg, e, $"[{Settings.CentralServerName}] You were removed as an alert recipient",
                            $"You have been removed from the {Settings.CentralServerName} alert recipients and will no longer receive these emails.");
                    }
                }
                return (200, (object?)Alertas.Vista());
            }
            if (cuerpo.TryGetProperty("remove", out var rm) && rm.ValueKind == JsonValueKind.True)
            {
                Alertas.QuitarSmtp();
                return (200, Alertas.Vista());
            }
            var nuevo = AvisosStore.ValidarSmtp(cuerpo.TryGetProperty("smtp", out var s) ? s : default);
            var para = AvisosStore.Email(cuerpo.TryGetProperty("test_to", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString()!.Trim() : "", "test email");
            try
            {
                await Correo.EnviarAsync(nuevo, [para], $"[{Settings.CentralServerName}] Test email",
                    $"This is a test email from {Settings.CentralServerName}. If you got it, alerts can be sent with this configuration.");
            }
            catch (EnvioFallidoException e)
            {
                return (422, Error("Not saved: " + e.Message));
            }
            Alertas.GuardarSmtp(nuevo);
            return (200, Alertas.Vista());
        });
    }

    private async Task Avisar(SmtpAjustes cfg, string para, string asunto, string cuerpo)
    {
        try
        {
            await Correo.EnviarAsync(cfg, [para], asunto, cuerpo);
        }
        catch (EnvioFallidoException)
        {
            // shortcut: el fallo del correo informativo no se muestra en la UI; si hace falta, devolverlo en la respuesta.
        }
    }

    private async Task PutAjustes(HttpContext ctx)
    {
        JsonElement parcial;
        try
        {
            var raw = await LeerCuerpo(ctx, long.MaxValue) ?? [];
            parcial = raw.Length == 0 ? JsonDocument.Parse("{}").RootElement.Clone() : JsonDocument.Parse(raw).RootElement.Clone();
        }
        catch (JsonException)
        {
            await Enviar(ctx, 400, Error("invalid JSON"));
            return;
        }
        await Guardado(ctx, () => Task.FromResult<(int, object?)>((200, AplicarAjustes(parcial))));
    }

    private async Task Post(HttpContext ctx)
    {
        var path = Camino(ctx);
        if (path == "/api/ingest")
        {
            await Ingest(ctx);
            return;
        }
        if (path == "/api/enroll")
        {
            await Enroll(ctx);
            return;
        }
        if (path == "/api/enroll/check")
        {
            await EnrollCheck(ctx);
            return;
        }
        if (path == "/api/enroll/codes")
        {
            await EnrollCodigos(ctx);
            return;
        }
        if (!HostOk(ctx) || ctx.Request.Headers["X-Monitor"].ToString() != "1")
        {
            await Enviar(ctx, 403, Error("forbidden"));
            return;
        }
        if (path is "/api/history/clear" or "/api/clear")
        {
            await Borrar(ctx);
            return;
        }
        if (path == "/api/settings")
        {
            await PutAjustes(ctx);
            return;
        }
        await Enviar(ctx, 404, Error("not found"));
    }

    private async Task Borrar(HttpContext ctx)
    {
        JsonElement cuerpo;
        try
        {
            var raw = await LeerCuerpo(ctx, long.MaxValue) ?? [];
            cuerpo = raw.Length == 0 ? JsonDocument.Parse("{}").RootElement.Clone() : JsonDocument.Parse(raw).RootElement.Clone();
        }
        catch (JsonException)
        {
            await Enviar(ctx, 400, Error("invalid JSON"));
            return;
        }
        if (cuerpo.ValueKind != JsonValueKind.Object || !cuerpo.TryGetProperty("confirm", out var c) || c.ValueKind != JsonValueKind.True)
        {
            await Enviar(ctx, 400, Error("missing confirmation: send {\"confirm\": true}"));
            return;
        }
        Dictionary<string, object?> info;
        try
        {
            info = Agregador.Clear();
        }
        catch (Exception e)
        {
            await Enviar(ctx, 500, Error(e));
            return;
        }
        var salida = new Dictionary<string, object?> { ["ok"] = true };
        foreach (var kv in info)
        {
            salida[kv.Key] = kv.Value;
        }
        await Enviar(ctx, 200, salida);
    }

    /// <summary><c>POST /api/ingest</c>: autenticación propia por Bearer del detector (no la guarda de host/X-Monitor).</summary>
    private async Task Ingest(HttpContext ctx)
    {
        ctx.Response.Headers["X-Monitor-Contract"] = ContratoVersion.Actual.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var hdr = ctx.Request.Headers.Authorization.ToString();
        var token = hdr.StartsWith("Bearer ", StringComparison.Ordinal) ? hdr["Bearer ".Length..].Trim() : "";
        var nombre = Registro.Resolver(token);
        if (nombre is null)
        {
            await Enviar(ctx, 401, Error("invalid or missing token (Authorization: Bearer <token>)"));
            return;
        }
        if (!ContratoSoportado(ctx))
        {
            await Enviar(ctx, 400, Error("unsupported contract: update the backend before the detectors"));
            return;
        }
        if (ctx.Request.Headers["X-Detector-Version"].ToString() is { Length: > 0 } vd)
        {
            _versionesDetector[nombre] = vd.Length > 32 ? vd[..32] : vd;
        }
        var largo = ctx.Request.ContentLength ?? 0;
        if (largo <= 0 || largo > IngestMaxBytes)
        {
            await Enviar(ctx, 400, Error("invalid or too large Content-Length"));
            return;
        }
        JsonDocument doc;
        try
        {
            var raw = await LeerCuerpo(ctx, IngestMaxBytes) ?? [];
            doc = JsonDocument.Parse(raw);
        }
        catch (JsonException)
        {
            await Enviar(ctx, 400, Error("invalid JSON"));
            return;
        }
        using (doc)
        {
            var raiz = doc.RootElement;
            if (raiz.ValueKind != JsonValueKind.Object)
            {
                await Enviar(ctx, 400, Error("invalid JSON"));
                return;
            }
            var eventos = Lista(raiz, "events");
            if (raiz.TryGetProperty("services", out var servicios) && servicios.ValueKind == JsonValueKind.Object && servicios.EnumerateObject().Any())
            {
                GuardarServicios(nombre, servicios);
            }
            var res = Lista(raiz, "res").Select(e => e.Clone()).ToList();
            JsonElement? avail = raiz.TryGetProperty("avail", out var a) && a.ValueKind == JsonValueKind.Object ? a.Clone() : null;
            try
            {
                var evs = eventos.Select(e => e.ValueKind == JsonValueKind.Object ? (object?)e.Deserialize<Evento>(JsonContrato.Opciones) : null).ToList();
                var (_, nRes) = Agregador.IngestPush(nombre, evs, res, avail);
                await Enviar(ctx, 200, new Dictionary<string, object?> { ["ok"] = true, ["received"] = (long)eventos.Count, ["res_received"] = (long)nRes,
                    ["push_interval_seconds"] = Settings.PushIntervalSeconds });
            }
            catch (Exception e)
            {
                await Enviar(ctx, 500, Error(e));
            }
        }
    }

    private static List<JsonElement> Lista(JsonElement objeto, string clave) =>
        objeto.TryGetProperty(clave, out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray().ToList() : [];
}
