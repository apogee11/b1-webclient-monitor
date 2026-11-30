using System.Text.Json;
using System.Text.Json.Nodes;
using B1Monitor.Backend.Core.Endpoints;
using B1Monitor.Contracts;

namespace B1Monitor.Backend.Core.OpenApi;

/// <summary>
/// Documento OpenAPI 3.0.3 de la API del servidor central. Se construye una vez y se cachea.
/// AL AÑADIR O QUITAR UNA RUTA EN <c>BackendApp.Router.cs</c> HAY QUE ACTUALIZAR <see cref="Rutas"/> y el test
/// <c>OpenApiDocumentoTests</c> (lista de rutas servidas).
/// </summary>
public static class OpenApiDocumento
{
    private static readonly Lazy<string> Texto = new(() => Construir().ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

    /// <summary>JSON del documento (UTF-8, con sangría).</summary>
    public static string Json() => Texto.Value;

    // ------------------------------------------------------------------ construcción
    private static JsonObject Construir()
    {
        var paths = new JsonObject();
        Rutas(paths);
        var raiz = new JsonObject
        {
            ["openapi"] = "3.0.3",
            ["info"] = new JsonObject
            {
                ["title"] = "Seidor B1 Web Client Monitor – Central server",
                ["version"] = VersionEndpoint.VersionBackend(),
                ["description"] =
                    "Central server API: receives what the detectors push (one per SAP server), stores the history and " +
                    "serves the UI. Read routes (GET) are public; write routes require the X-Monitor: 1 header and a loopback host, " +
                    "except /api/ingest (detector Bearer) and /api/enroll* (single-use enrollment code). " +
                    "Times are Unix seconds (float). The monitor is passive towards SAP.",
            },
            ["servers"] = new JsonArray(new JsonObject { ["url"] = "/", ["description"] = "This server" }),
            ["tags"] = new JsonArray(
                Etiqueta("Real time", "SSE channel and status."),
                Etiqueta("History", "Queries on the store (Activity, Resources, Availability)."),
                Etiqueta("Detectors", "Detector ingest, enrollment and health."),
                Etiqueta("Settings", "Live backend settings."),
                Etiqueta("Sessions", "Connected users (WebClient and Service Layer)."),
                Etiqueta("Maintenance", "Deletion, export and server information."),
                Etiqueta("Documentation", "This documentation.")),
            ["paths"] = paths,
            ["components"] = Componentes(),
        };
        return raiz;
    }

    private static JsonObject Etiqueta(string nombre, string desc) => new() { ["name"] = nombre, ["description"] = desc };

    private static JsonObject Componentes()
    {
        var c = new JsonObject
        {
            ["securitySchemes"] = new JsonObject
            {
                ["detectorBearer"] = new JsonObject
                {
                    ["type"] = "http",
                    ["scheme"] = "bearer",
                    ["description"] = "Detector token (Authorization: Bearer <token>), issued at enrollment or defined in topology.json.",
                },
                ["xMonitor"] = new JsonObject
                {
                    ["type"] = "apiKey",
                    ["in"] = "header",
                    ["name"] = "X-Monitor",
                    ["description"] = "Anti-CSRF guard for writes: must be '1'. The Host must also be loopback.",
                },
            },
            ["schemas"] = JsonNode.Parse(Esquemas())!.AsObject(),
        };
        // el resumen de evento usa las claves reales del contrato
        var props = new JsonObject();
        foreach (var k in SummaryKeys.Todas)
        {
            props[k] = k switch
            {
                "id" or "rev" or "port" or "status" or "req_size" or "res_size" or "flow" or "reqn" or "sql_n"
                    => new JsonObject { ["type"] = "integer", ["format"] = "int64", ["nullable"] = true },
                "ts" or "te" or "dur" or "ttfb" => new JsonObject { ["type"] = "number", ["nullable"] = true },
                _ => new JsonObject { ["type"] = "string", ["nullable"] = true },
            };
        }
        var ev = c["schemas"]!["EventoResumen"]!.AsObject();
        ev["properties"] = props;
        return c;
    }

    private static string Esquemas() => """
    {
      "Error": {
        "type": "object", "required": ["error"],
        "properties": { "error": { "type": "string", "description": "Human-readable error message." } }
      },
      "EventoResumen": {
        "type": "object",
        "description": "Summary of an event (SUMMARY_KEYS of the contract). Bodies and headers are not stored in the backend. Unknown origin = empty fields.",
        "additionalProperties": true
      },
      "MuestraRecursos": {
        "type": "object",
        "description": "Resource sample from a detector (every 2 s): CPU, memory, threads, I/O per service.",
        "required": ["t"],
        "properties": {
          "t": { "type": "number", "description": "Unix second of the sample." },
          "svc": { "type": "object", "additionalProperties": { "type": "object", "additionalProperties": true }, "description": "Metrics per service (cpu, cpu_core, ws, priv, threads, handles, ...)." }
        },
        "additionalProperties": true
      },
      "Disponibilidad": {
        "type": "object",
        "description": "Availability snapshot of the services watched by a detector (CONTRATOS §1).",
        "additionalProperties": true
      },
      "IngestRequest": {
        "type": "object",
        "properties": {
          "events": { "type": "array", "items": { "$ref": "#/components/schemas/EventoResumen" }, "description": "Batch of events (summary + local_id)." },
          "res": { "type": "array", "items": { "$ref": "#/components/schemas/MuestraRecursos" } },
          "services": { "type": "object", "additionalProperties": true, "description": "Services configured in the detector (ports and protocol)." },
          "avail": { "$ref": "#/components/schemas/Disponibilidad" }
        }
      },
      "IngestResponse": {
        "type": "object", "required": ["ok", "received", "res_received"],
        "properties": {
          "ok": { "type": "boolean" },
          "received": { "type": "integer", "format": "int64" },
          "res_received": { "type": "integer", "format": "int64" },
          "push_interval_seconds": { "type": "number", "description": "Seconds the detector must wait between pushes (backend setting); the detector applies it from the next cycle." }
        }
      },
      "EnrollRequest": {
        "type": "object", "required": ["code", "name", "version"],
        "properties": {
          "code": { "type": "string", "description": "Single-use enrollment code." },
          "name": { "type": "string", "description": "Name the detector registers under (unique)." },
          "version": { "type": "string", "description": "Detector version." },
          "services": { "type": "array", "items": { "type": "string" }, "description": "Services it watches (informational)." }
        }
      },
      "EnrollResponse": {
        "type": "object", "required": ["name", "token", "ingest_url"],
        "properties": {
          "name": { "type": "string" },
          "token": { "type": "string", "description": "Bearer token for /api/ingest. Delivered only once." },
          "ingest_url": { "type": "string", "description": "URL to push to." }
        }
      },
      "EnrollCheckRequest": {
        "type": "object", "required": ["code"],
        "properties": { "code": { "type": "string" } }
      },
      "EnrollCheckResponse": {
        "type": "object", "required": ["valid"],
        "properties": { "valid": { "type": "boolean", "enum": [true] } }
      },
      "EnrollCodeRequest": {
        "type": "object",
        "properties": {
          "ttl_seconds": { "type": "integer", "format": "int64", "description": "Lifetime of the code; defaults to the server one." },
          "label": { "type": "string", "description": "Free label to recognise the code." },
          "replace": { "type": "boolean", "description": "If true, revokes the earlier pending codes." }
        }
      },
      "EnrollCodeResponse": {
        "type": "object", "required": ["code", "expires_at", "connection_string"],
        "properties": {
          "code": { "type": "string" },
          "expires_at": { "type": "number", "description": "Unix second of expiry." },
          "label": { "type": "string", "nullable": true },
          "connection_string": { "type": "string", "description": "Connection string to paste into the detector installer." }
        }
      },
      "DetectorSalud": {
        "type": "object", "required": ["name", "up", "events_total", "origin"],
        "properties": {
          "name": { "type": "string" },
          "up": { "type": "boolean", "description": "Has pushed recently." },
          "last_seen": { "type": "number", "nullable": true, "description": "Unix second of the last push." },
          "events_total": { "type": "integer", "format": "int64" },
          "origin": { "type": "string", "enum": ["bd", "topology"], "description": "bd = enrolled by code; topology = topology.json." },
          "version": { "type": "string", "nullable": true }
        },
        "additionalProperties": true
      },
      "DetectoresRespuesta": {
        "type": "object", "required": ["detectors"],
        "properties": { "detectors": { "type": "array", "items": { "$ref": "#/components/schemas/DetectorSalud" } } }
      },
      "OkRespuesta": {
        "type": "object", "required": ["ok"],
        "properties": { "ok": { "type": "boolean" } },
        "additionalProperties": true
      },
      "VersionRespuesta": {
        "type": "object", "required": ["version", "contract", "name", "tls"],
        "properties": {
          "version": { "type": "string", "description": "Backend version." },
          "contract": { "type": "integer", "description": "Detector -> backend contract version." },
          "name": { "type": "string", "description": "Server name." },
          "tls": {
            "type": "object", "required": ["fingerprint_sha256", "not_after"],
            "properties": {
              "fingerprint_sha256": { "type": "string", "description": "SHA-256 fingerprint of the served certificate." },
              "not_after": { "type": "string", "description": "Expiry (UTC, ISO 8601)." }
            }
          }
        }
      },
      "Ajustes": {
        "type": "object",
        "description": "Live settings plus store state (read-only: purge, db_mb, file_mb, used_mb, events_est, retention_from, locations).",
        "properties": {
          "poll_interval_seconds": { "type": "number" },
          "push_interval_seconds": { "type": "number", "minimum": 1, "maximum": 3600, "description": "How often detectors send data to the backend (1.5 s by default). Longer = less network traffic but slower live view; outage detection waits max(30 s, 3 x this value)." },
          "retention_seconds": { "type": "integer", "format": "int64", "description": "History retention (30 days by default, max 365)." },
          "purge_interval_seconds": { "type": "integer", "format": "int64" },
          "max_db_mb": { "type": "integer", "format": "int64" },
          "detector_aliases": { "type": "object", "additionalProperties": { "type": "string" }, "description": "Server alias by detector name." },
          "central_server_name": { "type": "string", "maxLength": 60, "description": "Custom UI title (e.g. the environment). Absent = default title." },
          "purge": { "type": "object", "additionalProperties": true, "readOnly": true },
          "db_mb": { "type": "number", "readOnly": true },
          "file_mb": { "type": "number", "readOnly": true },
          "used_mb": { "type": "number", "readOnly": true, "description": "DB in use + WAL: what is compared with max_db_mb." },
          "locations": { "type": "object", "additionalProperties": true, "readOnly": true, "description": "store_path, data_dir, free_disk_mb (read-only)." },
          "events_est": { "type": "integer", "format": "int64", "readOnly": true },
          "retention_from": { "type": "number", "nullable": true, "readOnly": true }
        },
        "additionalProperties": true
      },
      "Avisos": {
        "type": "object",
        "description": "Alert settings. The SMTP host, port, security, user and password are never returned.",
        "properties": {
          "smtp": { "type": "object", "properties": {
            "configured": { "type": "boolean", "readOnly": true }, "sender": { "type": "string", "nullable": true, "readOnly": true } } },
          "recipients": { "type": "array", "items": { "$ref": "#/components/schemas/AvisosDestinatario" } }
        }
      },
      "AvisosDestinatario": {
        "type": "object", "required": ["email", "downtime", "high_usage"],
        "properties": {
          "email": { "type": "string" },
          "downtime": { "type": "boolean", "description": "Receives service outage alerts." },
          "high_usage": { "type": "boolean", "description": "Receives High resource usage alerts (CPU or memory of a server at 90% or more for 3 minutes)." },
          "recovery": { "type": "boolean", "description": "Also receives the 'restored' / 'back to normal' email for the alert types ticked above. Default: the request's notify_recovery, else false." }
        }
      },
      "AvisosDestinatariosPeticion": {
        "type": "object", "required": ["recipients"],
        "properties": {
          "recipients": { "type": "array", "maxItems": 100, "items": { "$ref": "#/components/schemas/AvisosDestinatario" } },
          "notify_recovery": { "type": "boolean", "description": "Deprecated: default for recipients that omit 'recovery'." }
        }
      },
      "AvisosSmtpPeticion": {
        "type": "object", "required": ["smtp", "test_to"],
        "properties": {
          "smtp": { "type": "object", "required": ["host", "port", "security", "user", "password", "sender"], "properties": {
            "host": { "type": "string" }, "port": { "type": "integer" }, "security": { "type": "string", "enum": ["ssl", "starttls", "none"] }, "user": { "type": "string" },
            "sender": { "type": "string" }, "password": { "type": "string", "writeOnly": true, "description": "Required when user is not empty: all fields must be sent again on every edit." } } },
          "test_to": { "type": "string", "description": "Recipient of the test email." }
        }
      },
      "AjustesParciales": {
        "type": "object",
        "description": "Any subset of the editable settings. An invalid value gives 400.",
        "properties": {
          "poll_interval_seconds": { "type": "number" },
          "push_interval_seconds": { "type": "number", "minimum": 1, "maximum": 3600 },
          "retention_seconds": { "type": "integer", "format": "int64" },
          "purge_interval_seconds": { "type": "integer", "format": "int64" },
          "max_db_mb": { "type": "integer", "format": "int64" },
          "detector_aliases": { "type": "object", "additionalProperties": { "type": "string" } },
          "central_server_name": { "type": "string", "maxLength": 60 }
        }
      },
      "ConfirmarBorrado": {
        "type": "object", "required": ["confirm"],
        "properties": { "confirm": { "type": "boolean", "enum": [true] } }
      },
      "Estado": {
        "type": "object",
        "description": "Server status: counters, ring, ingest per detector, detector health and store statistics.",
        "properties": {
          "packets": { "type": "integer", "format": "int64" },
          "stored": { "type": "integer", "format": "int64" },
          "total_events": { "type": "integer", "format": "int64" },
          "ring_mb": { "type": "number" },
          "errors": { "type": "integer", "format": "int64" },
          "uptime": { "type": "integer", "format": "int64" },
          "started": { "type": "number" },
          "ingest": { "type": "object", "additionalProperties": { "type": "object", "properties": { "events": { "type": "integer", "format": "int64" }, "last_seen": { "type": "number", "nullable": true } } } },
          "detectors": { "type": "array", "items": { "$ref": "#/components/schemas/DetectorSalud" } },
          "store": { "type": "object", "additionalProperties": true }
        },
        "additionalProperties": true
      },
      "Series": {
        "type": "object",
        "description": "Activity time series (buckets of requests/errors/p95) at the chosen resolution.",
        "additionalProperties": true
      },
      "Window": {
        "type": "object",
        "description": "Page of events around an instant (keyset by (ts,id)).",
        "properties": {
          "events": { "type": "array", "items": { "$ref": "#/components/schemas/EventoResumen" } },
          "schema": { "type": "array", "items": { "type": "string" } },
          "total": { "type": "integer", "format": "int64", "nullable": true }
        },
        "additionalProperties": true
      },
      "Sesiones": {
        "type": "object",
        "description": "Users connected to the WebClient and to Service Layer (identifiers always masked).",
        "additionalProperties": true
      }
    }
    """;

    // ------------------------------------------------------------------ ayudas de construcción
    private static JsonObject Ref(string esquema) => new() { ["$ref"] = "#/components/schemas/" + esquema };

    private static JsonObject Tipo(string tipo, string? formato = null, string? desc = null, string[]? enumerado = null)
    {
        var o = new JsonObject { ["type"] = tipo };
        if (formato is not null)
        {
            o["format"] = formato;
        }
        if (desc is not null)
        {
            o["description"] = desc;
        }
        if (enumerado is not null)
        {
            o["enum"] = new JsonArray(enumerado.Select(e => (JsonNode)JsonValue.Create(e)!).ToArray());
        }
        return o;
    }

    private static JsonObject Q(string nombre, JsonObject esquema, string desc, bool requerido = false) => new()
    {
        ["name"] = nombre, ["in"] = "query", ["required"] = requerido, ["description"] = desc, ["schema"] = esquema,
    };

    private static JsonObject Num(string desc = "") => Tipo("number", "double", desc.Length == 0 ? null : desc);

    private static JsonObject Ent(string desc = "") => Tipo("integer", "int64", desc.Length == 0 ? null : desc);

    private static JsonObject Cadena() => Tipo("string");

    private static JsonObject Camino(string nombre, string desc, JsonObject? esquema = null) => new()
    {
        ["name"] = nombre, ["in"] = "path", ["required"] = true, ["description"] = desc, ["schema"] = esquema ?? Cadena(),
    };

    private static readonly Dictionary<int, string> TextoError = new()
    {
        [400] = "Invalid request (bad parameter, JSON or body).",
        [401] = "Unauthorized.",
        [403] = "Forbidden: X-Monitor: 1 is missing, the host is not loopback, or it is not allowed from this machine.",
        [404] = "Not found.",
        [409] = "Conflict.",
        [422] = "Unprocessable.",
        [429] = "Too many attempts; retry after Retry-After seconds.",
        [500] = "Internal error.",
        [501] = "Method not supported.",
        [503] = "Service unavailable (too many SSE clients).",
    };

    private static JsonObject RespError(int codigo, string? desc = null)
    {
        var r = new JsonObject
        {
            ["description"] = desc ?? TextoError[codigo],
            ["content"] = Contenido("application/json", Ref("Error")),
        };
        if (codigo == 429)
        {
            r["headers"] = new JsonObject
            {
                ["Retry-After"] = new JsonObject { ["description"] = "Seconds to wait.", ["schema"] = Tipo("integer") },
            };
        }
        return r;
    }

    private static JsonObject Contenido(string tipo, JsonObject esquema) =>
        new() { [tipo] = new JsonObject { ["schema"] = esquema } };

    private static JsonObject Ok(JsonObject esquema, string desc = "Correcto.", string tipo = "application/json") =>
        new() { ["description"] = desc, ["content"] = Contenido(tipo, esquema) };

    private static JsonObject Cuerpo(string esquema, bool requerido = true) => new()
    {
        ["required"] = requerido,
        ["content"] = Contenido("application/json", Ref(esquema)),
    };

    private sealed record Operacion(
        string Resumen, string Etiqueta, string? Desc = null, JsonObject[]? Parametros = null, JsonObject? Cuerpo = null,
        JsonObject? Respuesta = null, int[]? Errores = null, string[]? Seguridad = null, string? OperacionId = null,
        Dictionary<int, string>? TextoErrores = null);

    private static JsonObject Op(Operacion o)
    {
        var res = new JsonObject { ["200"] = o.Respuesta ?? Ok(Ref("OkRespuesta")) };
        foreach (var c in (o.Errores ?? []).Concat([500]).Distinct().OrderBy(x => x))
        {
            res[c.ToString(System.Globalization.CultureInfo.InvariantCulture)] =
                RespError(c, o.TextoErrores is not null && o.TextoErrores.TryGetValue(c, out var t) ? t : null);
        }
        var j = new JsonObject { ["summary"] = o.Resumen, ["tags"] = new JsonArray(o.Etiqueta) };
        if (o.OperacionId is not null)
        {
            j["operationId"] = o.OperacionId;
        }
        if (o.Desc is not null)
        {
            j["description"] = o.Desc;
        }
        if (o.Parametros is { Length: > 0 })
        {
            j["parameters"] = new JsonArray(o.Parametros.Select(p => (JsonNode)p.DeepClone()).ToArray());
        }
        if (o.Cuerpo is not null)
        {
            j["requestBody"] = o.Cuerpo;
        }
        if (o.Seguridad is not null)
        {
            j["security"] = new JsonArray(o.Seguridad.Select(s => (JsonNode)new JsonObject { [s] = new JsonArray() }).ToArray());
        }
        j["responses"] = res;
        return j;
    }

    private static JsonObject[] Filtros() =>
    [
        Q("service", Cadena(), "Services, comma-separated (gate,tcli,...)."),
        Q("status", Cadena(), "Status classes or codes, comma-separated (2,4,5 or 200,404)."),
        Q("kind", Cadena(), "Event kinds, comma-separated (http,flow,ws,...)."),
        Q("q", Cadena(), "Free text over the URL and metadata."),
        Q("trace", Cadena(), "Trace (32-hex id)."),
        Q("sess", Cadena(), "Session (masked identifier)."),
        Q("err", Tipo("string", enumerado: ["0", "1", "true", "false"]), "1/true: errors only (4xx, 5xx and outages)."),
    ];

    private static JsonObject[] Mas(JsonObject[] a, params JsonObject[] b) => [.. a, .. b];

    private static readonly string[] Monitor = ["xMonitor"];

    // ------------------------------------------------------------------ rutas
    private static void Rutas(JsonObject p)
    {
        p["/api/stream"] = Get(Op(new Operacion("SSE 'full' channel (real time)", "Real time",
            "Server-Sent Events: first a 'snapshot' (recent events, resources, status) and then one 'batch' per packet; ping every 10 s. " +
            "Supports Last-Event-ID to resume.",
            [new JsonObject { ["name"] = "Last-Event-ID", ["in"] = "header", ["required"] = false, ["description"] = "Last hwm received.", ["schema"] = Cadena() }],
            Respuesta: Ok(Cadena(), "text/event-stream flow.", "text/event-stream"), Errores: [403, 503], OperacionId: "stream")));
        p["/api/stream/full"] = Get(Op(new Operacion("Alias of /api/stream", "Real time", "Same channel as /api/stream.",
            Respuesta: Ok(Cadena(), "text/event-stream flow.", "text/event-stream"), Errores: [403, 503], OperacionId: "streamFull")));
        p["/api/status"] = Get(Op(new Operacion("Server status", "Real time", Respuesta: Ok(Ref("Estado")), Errores: [403], OperacionId: "status")));
        p["/api/detectors"] = Get(Op(new Operacion("List of detectors and their health", "Detectors",
            "One entry per registered detector (enrolled by code or topology.json).",
            Respuesta: Ok(Ref("DetectoresRespuesta")), Errores: [403], OperacionId: "detectores")));
        p["/api/detectors/{name}"] = Delete(Op(new Operacion("Remove a detector", "Detectors",
            "Loopback only, with X-Monitor: 1. Revokes its token.",
            [Camino("name", "Detector name.")], Respuesta: Ok(Ref("OkRespuesta"), "Detector removed."),
            Errores: [403, 404], Seguridad: Monitor, OperacionId: "bajaDetector")));
        p["/api/alerts"] = Get(Op(new Operacion("Read alert settings", "Settings",
            "Only whether SMTP is configured and its sender, plus the recipients. Host, port, user and password are never returned.",
            Respuesta: Ok(Ref("Avisos")), Errores: [403], OperacionId: "avisosGet")));
        p["/api/alerts/recipients"] = Put(Op(new Operacion("Save alert recipients", "Settings",
            "Replaces the recipient list (emails are validated and de-duplicated) (each with its own recovery flag).",
            Cuerpo: Cuerpo("AvisosDestinatariosPeticion"), Respuesta: Ok(Ref("Avisos")), Errores: [400, 403], Seguridad: Monitor, OperacionId: "avisosDestinatarios")));
        p["/api/alerts/smtp"] = Put(Op(new Operacion("Test and save the SMTP", "Settings",
            "Sends a test email to test_to and ONLY saves if sending works. Every field, including the password, must be sent again.",
            Cuerpo: Cuerpo("AvisosSmtpPeticion"), Respuesta: Ok(Ref("Avisos")), Errores: [400, 403, 422], Seguridad: Monitor, OperacionId: "avisosSmtp",
            TextoErrores: new() { [422] = "The test email could not be sent (reason in error); nothing was saved." })));
        p["/api/settings"] = new JsonObject
        {
            ["get"] = Op(new Operacion("Read settings", "Settings", Respuesta: Ok(Ref("Ajustes")), Errores: [403], OperacionId: "ajustesGet")),
            ["put"] = Op(new Operacion("Change settings (partial)", "Settings", "Merges the fields sent. Applies live.",
                Cuerpo: Cuerpo("AjustesParciales"), Respuesta: Ok(Ref("Ajustes")), Errores: [400, 403], Seguridad: Monitor, OperacionId: "ajustesPut")),
            ["post"] = Op(new Operacion("Change settings (alias of PUT)", "Settings", "Same as PUT.",
                Cuerpo: Cuerpo("AjustesParciales"), Respuesta: Ok(Ref("Ajustes")), Errores: [400, 403], Seguridad: Monitor, OperacionId: "ajustesPost")),
        };

        p["/api/series"] = Get(Op(new Operacion("Activity series", "History", "Buckets of 60 s/10 min/1 h depending on the window (res=auto).",
            Mas(Filtros(),
                Q("from", Num(), "Start (default to-900 s). Alias: from_ts."),
                Q("from_ts", Num(), "Alias of from."),
                Q("to", Num(), "End (default now)."),
                Q("max_points", Ent(), "Max points (600)."),
                Q("res", Cadena(), "Resolution: auto, 60, 600 or 3600."),
                Q("since", Num(), "Only later buckets (incremental update).")),
            Respuesta: Ok(Ref("Series")), Errores: [400, 403], OperacionId: "series")));
        p["/api/events/window"] = Get(Op(new Operacion("Event window", "History", "Page of events from an instant backwards or forwards, keyset-paginated.",
            Mas(Filtros(),
                Q("ts", Num(), "Reference instant."),
                Q("dir", Tipo("string", enumerado: ["back", "fwd"]), "Direction (back by default)."),
                Q("after", Cadena(), "'ts:id' cursor of the previous page."),
                Q("limit", Ent(), "Page size (50)."),
                Q("from_ts", Num(), "Lower bound."),
                Q("to_ts", Num(), "Upper bound."),
                Q("total", Tipo("string", enumerado: ["0", "1", "true", "false"]), "Compute the total."),
                Q("cols", Cadena(), "Columns: full or the minimal ones.")),
            Respuesta: Ok(Ref("Window")), Errores: [400, 403], OperacionId: "ventana")));
        p["/api/resources/at"] = Get(Op(new Operacion("Resources at an instant", "History",
            Parametros: [Q("ts", Num(), "Instant.", true), Q("detector", Cadena(), "Detector (first one by default).")],
            Respuesta: Ok(Ref("MuestraRecursos"), "Nearest sample."), Errores: [400, 403], OperacionId: "recursosAt")));
        p["/api/resources/range"] = Get(Op(new Operacion("Resources over a range", "History", "Returns only ONE detector (the given one or the first); use /api/resources/chart for all.",
            Parametros: [Q("from", Num(), "Start.", true), Q("to", Num(), "End.", true), Q("max_points", Ent(), "Max points (150)."), Q("detector", Cadena(), "Detector.")],
            Respuesta: Ok(new JsonObject { ["type"] = "object", ["additionalProperties"] = true }), Errores: [400, 403], OperacionId: "recursosRange")));
        p["/api/resources/chart"] = Get(Op(new Operacion("Resources for the chart", "History", "Columns per detector: t and svc.<name>.{cpu,cpu_core,priv}; gap = null.",
            Parametros: [Q("from", Num(), "Start.", true), Q("to", Num(), "End.", true), Q("max_points", Ent(), "Max points (300)."), Q("detector", Cadena(), "Limit to one detector.")],
            Respuesta: Ok(new JsonObject { ["type"] = "object", ["additionalProperties"] = true }), Errores: [400, 403], OperacionId: "recursosChart")));
        p["/api/availability"] = Get(Op(new Operacion("Service outages", "History", "Down/no-data intervals per service and detector.",
            Parametros: [Q("from", Num(), "Start.", true), Q("to", Num(), "End.", true)],
            Respuesta: Ok(new JsonObject { ["type"] = "object", ["additionalProperties"] = true }), Errores: [400, 403], OperacionId: "disponibilidad")));
        p["/api/event/{id}"] = Get(Op(new Operacion("One event by id", "History",
            Parametros: [Camino("id", "Global event id.", Ent())],
            Respuesta: Ok(Ref("EventoResumen")), Errores: [403, 404], OperacionId: "evento",
            TextoErrores: new() { [404] = "The event is no longer in the store." })));
        p["/api/export"] = Get(Op(new Operacion("Export events", "Maintenance", "Downloads a JSON with the latest events (attachment b1monitor-export.json).",
            Respuesta: Ok(new JsonObject { ["type"] = "array", ["items"] = Ref("EventoResumen") }, "List of events."), Errores: [403], OperacionId: "exportar")));
        p["/api/events"] = Get(Op(new Operacion("Paged event query", "History",
            Parametros:
            [
                Q("from_ts", Num(), "Start."), Q("to_ts", Num(), "End."), Q("service", Cadena(), "Service."),
                Q("status", Ent(), "HTTP status."), Q("kind", Cadena(), "Kind."), Q("page", Ent(), "Page (1)."),
                Q("page_size", Ent(), "Size (50)."), Q("order", Tipo("string", enumerado: ["asc", "desc"]), "Order by ts."),
            ],
            Respuesta: Ok(new JsonObject { ["type"] = "object", ["additionalProperties"] = true }), Errores: [400, 403], OperacionId: "eventos")));
        p["/api/timeline"] = Get(Op(new Operacion("Timeline (buckets)", "History",
            Parametros: [Q("from_ts", Num(), "Start."), Q("to_ts", Num(), "End."), Q("resolution", Ent(), "Seconds per bucket (60).")],
            Respuesta: Ok(new JsonObject { ["type"] = "object", ["additionalProperties"] = true }), Errores: [400, 403], OperacionId: "timeline")));
        p["/api/config"] = Get(Op(new Operacion("Known services and detectors", "Detectors",
            Respuesta: Ok(new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["services"] = new JsonObject { ["type"] = "object", ["additionalProperties"] = true },
                    ["detectors"] = new JsonObject { ["type"] = "array", ["items"] = Cadena() },
                },
            }), Errores: [403], OperacionId: "config")));
        p["/api/sessions"] = Get(Op(new Operacion("Connected users", "Sessions", "WebClient and Service Layer are separate sessions; expiry = 30 min of inactivity.",
            Parametros: [Q("at", Num(), "Instant (default now).")],
            Respuesta: Ok(Ref("Sesiones")), Errores: [400, 403], OperacionId: "sesiones")));

        p["/api/history/clear"] = Post(Op(new Operacion("Clear the history", "Maintenance", "Destructive: requires {\"confirm\": true}.",
            Cuerpo: Cuerpo("ConfirmarBorrado"), Respuesta: Ok(Ref("OkRespuesta"), "Cleared (with statistics)."),
            Errores: [400, 403], Seguridad: Monitor, OperacionId: "borrarHistorico")));
        p["/api/clear"] = Post(Op(new Operacion("Clear the history (alias)", "Maintenance", "Same as /api/history/clear.",
            Cuerpo: Cuerpo("ConfirmarBorrado"), Respuesta: Ok(Ref("OkRespuesta"), "Cleared (with statistics)."),
            Errores: [400, 403], Seguridad: Monitor, OperacionId: "borrarAlias")));

        p["/api/ingest"] = Post(Op(new Operacion("Detector ingest", "Detectors",
            "A detector pushes a batch (events, resource samples, services, availability). Content-Length is required (never chunked). " +
            "Does not require X-Monitor: it authenticates with the detector Bearer.",
            [new JsonObject
            {
                ["name"] = "X-Monitor-Contract", ["in"] = "header", ["required"] = false,
                ["description"] = "Detector -> backend contract version (optional).", ["schema"] = Tipo("integer"),
            }],
            Cuerpo("IngestRequest"), Ok(Ref("IngestResponse")), [400, 401], ["detectorBearer"], "ingest",
            new() { [400] = "Invalid or too large Content-Length, or invalid JSON.", [401] = "Invalid or missing token." })));
        p["/api/enroll"] = Post(Op(new Operacion("Enroll a detector with a code", "Detectors",
            "The detector redeems a single-use code and receives its token. Public (the code is the credential). " +
            "An invalid, expired or already used code gives 401 without saying which.",
            Cuerpo: Cuerpo("EnrollRequest"), Respuesta: Ok(Ref("EnrollResponse")), Errores: [400, 401, 409, 429], OperacionId: "alta",
            TextoErrores: new()
            {
                [400] = "Invalid body (code, name or version missing).",
                [401] = "Invalid, expired or used code.",
                [409] = "The name is already in use.",
            })));
        p["/api/enroll/check"] = Post(Op(new Operacion("Check an enrollment code", "Detectors", "Does not consume the code.",
            Cuerpo: Cuerpo("EnrollCheckRequest"), Respuesta: Ok(Ref("EnrollCheckResponse"), "Valid code."), Errores: [400, 401, 429],
            OperacionId: "altaComprobar", TextoErrores: new() { [401] = "Invalid, expired or used code." })));
        p["/api/enroll/codes"] = Post(Op(new Operacion("Issue an enrollment code", "Detectors", "Loopback only, with X-Monitor: 1.",
            Cuerpo: Cuerpo("EnrollCodeRequest", false), Respuesta: Ok(Ref("EnrollCodeResponse")), Errores: [400, 403],
            Seguridad: Monitor, OperacionId: "altaCodigo")));
        p["/api/version"] = Get(Op(new Operacion("Server version and TLS identity", "Maintenance",
            "Lets the detector installer pin the certificate fingerprint (TOFU).",
            Respuesta: Ok(Ref("VersionRespuesta")), Errores: [403], OperacionId: "version")));

        p["/api/docs"] = Get(Op(new Operacion("Documentation viewer", "Documentation", "Embedded Swagger UI (no CDN).",
            Respuesta: Ok(Cadena(), "HTML page.", "text/html"), Errores: [403], OperacionId: "docs")));
        p["/api/docs/openapi.json"] = Get(Op(new Operacion("OpenAPI document", "Documentation", "This document.",
            Respuesta: Ok(new JsonObject { ["type"] = "object", ["additionalProperties"] = true }), Errores: [403], OperacionId: "openapiJson")));
        p["/api/docs/assets/{fichero}"] = Get(Op(new Operacion("Viewer static asset", "Documentation", "Allow-list of embedded files.",
            [Camino("fichero", "Asset name (swagger-ui-bundle.js, swagger-ui.css, swagger-init.js).")],
            Respuesta: Ok(Tipo("string", "binary"), "Asset content.", "application/octet-stream"), Errores: [403, 404], OperacionId: "docsAsset")));
    }

    private static JsonObject Get(JsonObject op) => new() { ["get"] = op };

    private static JsonObject Post(JsonObject op) => new() { ["post"] = op };

    private static JsonObject Put(JsonObject op) => new() { ["put"] = op };

    private static JsonObject Delete(JsonObject op) => new() { ["delete"] = op };
}
