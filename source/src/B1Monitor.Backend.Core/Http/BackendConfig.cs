using System.Text.Json;
using B1Monitor.Backend.Core.Tls;

namespace B1Monitor.Backend.Core.Http;

/// <summary>
/// <c>config.json</c> del backend. Acepta las claves del backend Python (<c>listen_host</c>, <c>listen_port</c>,
/// <c>ring_events</c>, <c>store_path</c>...) y añade <c>data_dir</c>, <c>settings_path</c>, <c>topology_path</c>,
/// <c>ui_dist</c>, <c>public_host</c> (nombre con el que los detectores llegan) y <c>tls</c> (<c>enabled</c>, <c>dir</c>, <c>names</c>, <c>ips</c>, <c>service_account</c>). Las rutas relativas
/// cuelgan de la carpeta de datos (o, la UI, de la carpeta del exe).
/// </summary>
public static class BackendConfig
{
    /// <summary>Lee el fichero y compone las opciones. <paramref name="http"/> fuerza HTTP plano (solo pruebas / red cerrada).</summary>
    public static BackendOptions Cargar(string ruta, string carpetaExe, bool http = false, string? host = null, int? puerto = null,
        string? guardar = null, Action<string>? log = null)
    {
        var raiz = JsonDocument.Parse(File.ReadAllBytes(ruta)).RootElement;
        string? Texto(string k) => raiz.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String && v.GetString()!.Length > 0 ? v.GetString() : null;
        double Num(string k, double d) => raiz.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : d;

        var carpetaConfig = Path.GetDirectoryName(Path.GetFullPath(ruta))!;
        var datos = Path.GetFullPath(Path.Combine(carpetaConfig, Texto("data_dir") ?? "data"));
        Directory.CreateDirectory(datos);
        string Ruta(string? valor, string defecto) => valor is null ? Path.Combine(datos, defecto) : Path.GetFullPath(Path.Combine(datos, valor));

        var listenHost = host ?? Texto("listen_host") ?? "127.0.0.1";
        var tls = raiz.TryGetProperty("tls", out var t) && t.ValueKind == JsonValueKind.Object ? t : (JsonElement?)null;
        var tlsActivo = !http && (tls is null || !tls.Value.TryGetProperty("enabled", out var en) || en.ValueKind != JsonValueKind.False);
        System.Security.Cryptography.X509Certificates.X509Certificate2? cert = null;
        if (tlsActivo)
        {
            var dirTls = Ruta(tls is { } tt && tt.TryGetProperty("dir", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null, "tls");
            List<string> Lista(string k) => tls is { } x && x.TryGetProperty(k, out var a) && a.ValueKind == JsonValueKind.Array
                ? a.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList() : [];
            var cuenta = tls is { } y && y.TryGetProperty("service_account", out var sa) && sa.ValueKind == JsonValueKind.String ? sa.GetString() : null;
            cert = new CertService().AsegurarCertificado(dirTls, Lista("names"), Lista("ips"), cuenta);
        }
        return new BackendOptions
        {
            ListenHost = listenHost,
            ListenPort = puerto ?? (int)Num("listen_port", 8899),
            StorePath = Ruta(Texto("store_path"), "monitor.sqlite"),
            SettingsPath = Ruta(Texto("settings_path"), "runtime_settings.json"),
            TopologyPath = Texto("topology_path") is { } tp ? Path.GetFullPath(Path.Combine(datos, tp)) : Path.Combine(datos, "topology.json"),
            UiDist = Path.GetFullPath(Texto("ui_dist") is { } ui ? Path.Combine(carpetaExe, ui) : Path.Combine(carpetaExe, "dist")),
            RingEvents = (int)Num("ring_events", 800),
            RingBytesBudget = (long)Num("ring_bytes_budget", 5_000_000),
            FullFlushInterval = Num("full_flush_interval", 0.5),
            UiSnapshotEvents = (int)Num("ui_snapshot_events", 700),
            ResourceSnapshot = (int)Num("resource_snapshot", 60),
            ResourceHistory = (int)Num("resource_history", 200),
            PersistIntervalSeconds = Num("persist_interval_seconds", 10),
            MaxScanRows = (int)Num("max_scan_rows", 500_000),
            ScanBudgetSeconds = Num("scan_budget_seconds", 0.4),
            ExportMaxEvents = (int)Num("export_max_events", 4000),
            SaveDir = guardar ?? Texto("save_dir"),
            PublicHost = Texto("public_host"),
            Certificado = cert,
            Log = log,
        };
    }
}
