using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using B1Monitor.Contracts;
using B1Monitor.Detector.Core.Availability;
using B1Monitor.Detector.Core.Capture;
using B1Monitor.Detector.Core.Logs;
using B1Monitor.Detector.Core.Push;

namespace B1Monitor.Detector.Core.Config;

/// <summary>Sección <c>install</c> del config (la rellenan los subcomandos de instalación).</summary>
public sealed class InstallConfig
{
    /// <summary>Fichero (con ACL restringida) donde <c>alta</c> guardó el token; el config no lleva el token.</summary>
    [JsonPropertyName("token_file")]
    public string? TokenFile { get; set; }

    /// <summary>
    /// <c>install-service</c> concedió lectura a la cuenta del servicio sobre la carpeta de logs del Web Client (porque no la tenía):
    /// <c>uninstall</c> la quita. Si ya la tenía, no se toca el ACL de SAP y esto es <c>false</c>.
    /// </summary>
    [JsonPropertyName("webclient_logs_acl_granted")]
    public bool WebclientLogsAclGranted { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

/// <summary>
/// <c>config.json</c> del detector. Mismas claves y valores por defecto que el JSON de <c>src/detector/detector/config.json</c>
/// (las que lee <c>api.py</c>, <c>engine.py</c>, <c>pusher.py</c>, <c>avail.py</c>), más <c>push.pinned_sha256</c>,
/// <c>push.allow_insecure_http</c> e <c>install</c>. Las claves desconocidas y los campos <c>_comment*</c> se conservan al
/// reescribir (en cada nivel, vía <see cref="JsonExtensionDataAttribute"/>; al guardar van detrás de las conocidas).
/// </summary>
public sealed class DetectorConfig
{
    /// <summary>Valor de plantilla que equivale a «sin token»: se sustituye por uno aleatorio (modo manual heredado).</summary>
    public const string TokenPlantilla = "CHANGE_ME";

    private static readonly JsonSerializerOptions Opciones = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,        // como ensure_ascii=False
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new EnteroTolerante(), new EnteroLargoTolerante(), new DecimalTolerante() },
    };

    [JsonPropertyName("name")]
    public string Name { get; set; } = "detector";

    [JsonPropertyName("listen_host")]
    public string ListenHost { get; set; } = "127.0.0.1";

    [JsonPropertyName("listen_port")]
    public int ListenPort { get; set; } = 8901;

    [JsonPropertyName("token")]
    public string Token { get; set; } = "";

    [JsonPropertyName("webclient_logs")]
    public string WebclientLogs { get; set; } = "C:/Program Files/SAP/SAP Business One Web Client/logs";

    [JsonPropertyName("extra_interfaces")]
    public List<string> ExtraInterfaces { get; set; } = new();

    [JsonPropertyName("capture")]
    public CaptureOptions Capture
    {
        get => _capture;
        set => _capture = value ?? new();          // «capture»: null equivale a los valores por defecto
    }

    private CaptureOptions _capture = new();

    /// <summary>Seguimiento de los <c>perf-trace-*.log</c> del Web Client (fuente principal sin sniffer).</summary>
    [JsonPropertyName("perf_trace")]
    public PerfTraceOptions PerfTrace
    {
        get => _perfTrace;
        set => _perfTrace = value ?? new();
    }

    private PerfTraceOptions _perfTrace = new();

    [JsonPropertyName("push")]
    public PushOptions Push
    {
        get => _push;
        set => _push = value ?? new();             // «push»: null equivale a los valores por defecto
    }

    private PushOptions _push = new();

    [JsonPropertyName("max_body_bytes")]
    public int MaxBodyBytes { get; set; } = 262144;

    [JsonPropertyName("ring_events")]
    public int RingEvents { get; set; } = 800;

    [JsonPropertyName("ring_bytes_budget")]
    public long RingBytesBudget { get; set; } = 5_000_000;

    [JsonPropertyName("ui_snapshot_events")]
    public int UiSnapshotEvents { get; set; } = 700;

    [JsonPropertyName("resource_interval")]
    public double ResourceInterval { get; set; } = 3.0;

    [JsonPropertyName("resource_history")]
    public int ResourceHistory { get; set; } = 200;

    [JsonPropertyName("resource_snapshot")]
    public int ResourceSnapshot { get; set; } = 60;

    /// <summary>Ruta del SQLite local; vacía = <c>detector.sqlite</c> en la carpeta de datos.</summary>
    [JsonPropertyName("store_path")]
    public string StorePath { get; set; } = "";

    [JsonPropertyName("store_max_events")]
    public int StoreMaxEvents { get; set; } = 15000;

    [JsonPropertyName("export_max_events")]
    public int ExportMaxEvents { get; set; } = 4000;

    [JsonPropertyName("events_page_limit")]
    public int EventsPageLimit { get; set; } = 500;

    [JsonPropertyName("resources_page_limit")]
    public int ResourcesPageLimit { get; set; } = 200;

    /// <summary>Carpeta donde guardar los eventos completos en JSONL diarios; vacía = no guardar.</summary>
    [JsonPropertyName("save_dir")]
    public string SaveDir { get; set; } = "";

    [JsonPropertyName("availability")]
    public AvailabilityOptions Availability
    {
        get => _availability;
        set => _availability = value ?? new();     // «availability»: null equivale a los valores por defecto
    }

    private AvailabilityOptions _availability = new();

    [JsonPropertyName("services")]
    public Dictionary<string, ServicioCatalogo> Services
    {
        get => _services;
        set => _services = QuitarSql(value);       // «services»: null = catálogo vacío
    }

    /// <summary>
    /// SQL Server no se monitoriza (ni llamadas, ni recursos, ni disponibilidad): una entrada <c>sql</c> (o con protocolo
    /// <c>tds</c>) de un <c>config.json</c> antiguo se ignora en vez de fallar.
    /// </summary>
    private static Dictionary<string, ServicioCatalogo> QuitarSql(Dictionary<string, ServicioCatalogo>? valor)
    {
        var r = new Dictionary<string, ServicioCatalogo>(valor ?? new(), StringComparer.Ordinal);
        foreach (var k in r.Where(kv => kv.Key.Equals("sql", StringComparison.OrdinalIgnoreCase)
                                        || string.Equals(kv.Value?.Proto, "tds", StringComparison.OrdinalIgnoreCase)).Select(kv => kv.Key).ToList())
        {
            r.Remove(k);
        }
        return r;
    }

    private Dictionary<string, ServicioCatalogo> _services = new();

    [JsonPropertyName("install")]
    public InstallConfig? Install { get; set; }

    /// <summary>Claves de la raíz (p. ej. <c>_comment*</c>) que este programa no conoce: se conservan al reescribir.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }

    public static DetectorConfig Leer(string json) =>
        JsonSerializer.Deserialize<DetectorConfig>(json, Opciones) ?? throw new InvalidDataException("config.json is empty.");

    public static DetectorConfig Cargar(string ruta) => Leer(File.ReadAllText(ruta, System.Text.Encoding.UTF8));

    public string Serializar() => JsonSerializer.Serialize(this, Opciones);

    /// <summary>Escribe el fichero entero de forma atómica (temporal + reemplazo), UTF-8 sin BOM.</summary>
    public void Guardar(string ruta)
    {
        var temporal = ruta + ".tmp";
        File.WriteAllText(temporal, Serializar(), new System.Text.UTF8Encoding(false));
        File.Move(temporal, ruta, overwrite: true);
    }

    /// <summary>
    /// Modo manual heredado (como <c>api.py</c>): si falta el token o es <c>CHANGE_ME</c> genera uno aleatorio y lo guarda en
    /// <paramref name="ruta"/>. Nunca escribe el token en los mensajes. Devuelve <c>true</c> si se generó uno.
    /// Si no se puede guardar avisa por <paramref name="registro"/> y el token vale solo para este arranque.
    /// </summary>
    public bool AsegurarToken(string ruta, Action<string> registro)
    {
        if (!string.IsNullOrEmpty(Token) && Token != TokenPlantilla)
        {
            return false;
        }
        Token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        try
        {
            Guardar(ruta);
            registro($"Token generated and saved in {ruta} (copy it to the backend configuration).");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            registro($"WARNING: could not save the generated token in {ruta} ({e.Message}); it will be regenerated on every start " +
                     "unless you write it into the file by hand.");
        }
        return true;
    }

    /// <summary>Opciones de captura con las IPs extra de la raíz del config ya incorporadas.</summary>
    public CaptureOptions OpcionesCaptura() => new()
    {
        Mode = Capture.Mode,
        Interfaces = Capture.Interfaces,
        AllowLoopback = Capture.AllowLoopback,
        ExtraInterfaces = ExtraInterfaces,
    };
}
