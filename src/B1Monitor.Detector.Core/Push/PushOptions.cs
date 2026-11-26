using System.Text.Json;
using System.Text.Json.Serialization;

namespace B1Monitor.Detector.Core.Push;

/// <summary>Ajustes del envío al backend (sección <c>push</c> del <c>config.json</c>).</summary>
public sealed class PushOptions
{
    /// <summary>URL completa de <c>POST /api/ingest</c>. Vacía = el detector no empuja nada.</summary>
    [JsonPropertyName("backend_url")]
    public string BackendUrl { get; set; } = "";

    /// <summary>Ruta a un certificado de CA propia para validar un <c>https://</c> (alternativa a la huella).</summary>
    [JsonPropertyName("ca_cert")]
    public string? CaCert { get; set; }

    /// <summary>Huella SHA-256 del certificado del backend (pinning, ADR 0005).</summary>
    [JsonPropertyName("pinned_sha256")]
    public string? PinnedSha256 { get; set; }

    /// <summary>Permite <c>http://</c>: solo escrito a mano en <c>config.json</c> (red de pruebas o backend Python).</summary>
    [JsonPropertyName("allow_insecure_http")]
    public bool AllowInsecureHttp { get; set; }

    [JsonPropertyName("batch_max_events")]
    public int BatchMaxEvents { get; set; } = 500;

    [JsonPropertyName("interval_seconds")]
    public double IntervalSeconds { get; set; } = 1.5;

    [JsonPropertyName("timeout_seconds")]
    public double TimeoutSeconds { get; set; } = 8.0;

    /// <summary>Claves de <c>push</c> que este programa no conoce: se conservan al reescribir el fichero.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}
