using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using B1Monitor.Contracts;
using B1Monitor.Detector.Core;
using B1Monitor.Detector.Core.Capture;
using B1Monitor.Detector.Core.Config;
using B1Monitor.Detector.Tests.Support;

namespace B1Monitor.Interop.Tests.Support;

/// <summary>Un detector .NET real (DetectorHost) que reproduce un escenario de paquetes golden y empuja a una URL de ingest.</summary>
public sealed class DetectorEscenario : IAsyncDisposable
{
    public const string Version = "9.9.9-interop";

    private readonly DetectorHost _host;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(10) };

    private DetectorEscenario(DetectorHost host, ReplayPacketSource replay, DetectorConfig cfg)
    {
        _host = host;
        Replay = replay;
        Config = cfg;
    }

    public ReplayPacketSource Replay { get; }
    public DetectorConfig Config { get; }

    public static async Task<DetectorEscenario> IniciarAsync(string escenario, string carpeta, string nombre, string token,
        string ingestUrl, string? huella, bool permitirHttp)
    {
        var meta = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(RepoPaths.Golden, "packets", escenario + ".meta.json"))).RootElement;
        Directory.CreateDirectory(Path.Combine(carpeta, "logs"));
        var cfg = new DetectorConfig
        {
            Name = nombre,
            ListenPort = PuertosLibres.Obtener(),
            Token = token,
            WebclientLogs = Path.Combine(carpeta, "logs"),
            StorePath = Path.Combine(carpeta, "d.sqlite"),
            MaxBodyBytes = meta.GetProperty("max_body_bytes").GetInt32(),
            Capture = { Sniffer = true },                  // la reproducción de paquetes es el sniffer
            ResourceInterval = 0.5,
            Availability = { IntervalSeconds = 0.5 },
            Push = { BackendUrl = ingestUrl, AllowInsecureHttp = permitirHttp, IntervalSeconds = 0.3, PinnedSha256 = huella, TimeoutSeconds = 3 },
            Services = JsonContrato.Leer<Dictionary<string, ServicioCatalogo>>(System.Text.Encoding.UTF8.GetBytes(meta.GetProperty("services").GetRawText()))!,
        };
        var replay = new ReplayPacketSource(Path.Combine(RepoPaths.Golden, "packets", escenario + ".packets.jsonl"));
        var host = new DetectorHost(cfg, new SistemaEscenario(meta).Dependencias(replay),
            new DetectorHostOpciones { CarpetaDatos = carpeta, Version = Version });
        await host.IniciarAsync();
        return new DetectorEscenario(host, replay, cfg);
    }

    /// <summary>Eventos que el detector tiene en su almacén local (API local de solo lectura), como filas (columna -> valor).</summary>
    public async Task<List<JsonObject>> EventosLocalesAsync()
    {
        using var m = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{_host.PuertoApi}/api/events?since=0&limit=5000");
        m.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Config.Token);
        using var r = await _http.SendAsync(m);
        r.EnsureSuccessStatusCode();
        var j = JsonNode.Parse(await r.Content.ReadAsStringAsync())!;
        return Filas(j["schema"]!.AsArray(), j["events"]!.AsArray());
    }

    public static List<JsonObject> Filas(JsonArray esquema, JsonArray filas)
    {
        var cols = esquema.Select(c => c!.GetValue<string>()).ToList();
        return filas.Select(f =>
        {
            var o = new JsonObject();
            for (var i = 0; i < cols.Count; i++)
            {
                o[cols[i]] = f![i]?.DeepClone();
            }
            return o;
        }).ToList();
    }

    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        await _host.DisposeAsync();
    }
}
