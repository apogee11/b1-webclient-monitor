using System.Text.Json;
using B1Monitor.Detector.Core.Config;
using B1Monitor.Detector.Tests.Support;

namespace B1Monitor.Detector.Tests;

/// <summary>A14: <c>DetectorConfig</c> lee y reescribe el <c>config.json</c> actual sin perder claves.</summary>
public sealed class DetectorConfigTests : IDisposable
{
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "b1mon_cfg_" + Guid.NewGuid().ToString("N")[..8]);

    public DetectorConfigTests() => Directory.CreateDirectory(_tmp);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_tmp, true);
        }
        catch (IOException)
        {
            // temporal
        }
    }

    /// <summary>
    /// Comprueba que <paramref name="b"/> contiene todo <paramref name="a"/> (números por valor, objetos sin orden; <paramref name="b"/>
    /// puede añadir claves nuevas con su valor por defecto). Devuelve la ruta de la primera diferencia, nunca valores.
    /// </summary>
    private static string? Diferencia(JsonElement a, JsonElement b, string ruta = "$")
    {
        if (a.ValueKind != b.ValueKind && !(a.ValueKind is JsonValueKind.True or JsonValueKind.False && b.ValueKind is JsonValueKind.True or JsonValueKind.False))
        {
            return ruta;
        }
        switch (a.ValueKind)
        {
            case JsonValueKind.Object:
                var pa = a.EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
                var pb = b.EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
                foreach (var (k, va) in pa)
                {
                    if (!pb.TryGetValue(k, out var vb))
                    {
                        return ruta + "." + k;
                    }
                    if (Diferencia(va, vb, ruta + "." + k) is { } d)
                    {
                        return d;
                    }
                }
                return null;
            case JsonValueKind.Array:
                var la = a.EnumerateArray().ToList();
                var lb = b.EnumerateArray().ToList();
                if (la.Count != lb.Count)
                {
                    return ruta;
                }
                return la.Select((x, i) => Diferencia(x, lb[i], $"{ruta}[{i}]")).FirstOrDefault(d => d is not null);
            case JsonValueKind.Number:
                return a.GetDouble() == b.GetDouble() ? null : ruta;
            case JsonValueKind.String:
                return a.GetString() == b.GetString() ? null : ruta;
            default:
                return a.ValueKind == b.ValueKind && a.ToString() == b.ToString() ? null : ruta;
        }
    }

    [Fact]
    public void PlantillaDeDesarrollo_SeLeeYDaLaIdaYVueltaSinPerderClaves()
    {
        var texto = File.ReadAllText(Path.Combine(RepoPaths.Raiz, "tests", "fixtures", "detector.config.template.json"));
        var cfg = DetectorConfig.Leer(texto);

        Assert.Equal("detector-local", cfg.Name);
        Assert.Equal(8911, cfg.ListenPort);
        Assert.False(string.IsNullOrEmpty(cfg.Token));
        Assert.Equal("auto", cfg.Capture.Mode);
        Assert.True(cfg.Capture.AllowLoopback);
        Assert.StartsWith("http", cfg.Push.BackendUrl, StringComparison.Ordinal);
        Assert.Equal(500, cfg.Push.BatchMaxEvents);
        Assert.Equal(1.5, cfg.Push.IntervalSeconds);
        Assert.Equal(15000, cfg.StoreMaxEvents);
        Assert.True(cfg.Availability.Enabled);
        Assert.Equal(2, cfg.Availability.ConfirmFailures);
        Assert.Equal(12, cfg.Services.Count);
        Assert.Equal(11, cfg.Services["servicelayer"].Ports.Count);
        Assert.False(cfg.Services.ContainsKey("sql"));                    // SQL Server no se monitoriza
        Assert.Contains("_comment", cfg.Extra!.Keys);                     // los comentarios se conservan
        Assert.Contains("_comment_push", cfg.Extra!.Keys);

        var original = JsonDocument.Parse(texto).RootElement;
        var vuelta = JsonDocument.Parse(cfg.Serializar()).RootElement;
        Assert.True(Diferencia(original, vuelta) is null, "diferencia en: " + Diferencia(original, vuelta));
    }

    [Fact]
    public void ClavesDesconocidas_EnCadaNivel_SeConservanAlReescribir()
    {
        const string json = """
            {
              "_comment": "hola",
              "listen_port": 18901,
              "raro": {"a": [1, 2]},
              "capture": {"mode": "explicit", "interfaces": ["10.0.0.5"], "otra": 7},
              "push": {"backend_url": "https://b:8899/api/ingest", "pinned_sha256": "AB", "allow_insecure_http": true, "futuro": "x"},
              "availability": {"enabled": false, "remote_targets": [{"service": "sld", "host": "h", "port": 40000, "nota": "n"}], "mas": 1},
              "services": {"gate": {"ports": [4433], "proto": "tls", "probe": false, "extra_svc": true}},
              "install": {"service_name": "X", "data_dir": "C:/d"}
            }
            """;
        var cfg = DetectorConfig.Leer(json);
        Assert.Equal(18901, cfg.ListenPort);
        Assert.Equal("explicit", cfg.Capture.Mode);
        Assert.Equal("AB", cfg.Push.PinnedSha256);
        Assert.True(cfg.Push.AllowInsecureHttp);
        Assert.Equal("sld", cfg.Availability.RemoteTargets[0].Service);
        Assert.False(cfg.Services["gate"].Probe!.Value);
        Assert.NotNull(cfg.Install);

        var vuelta = cfg.Serializar();
        // lo conocido sale con los valores leídos; lo desconocido, intacto
        var v = JsonDocument.Parse(vuelta).RootElement;
        Assert.Equal("hola", v.GetProperty("_comment").GetString());
        Assert.Equal(2, v.GetProperty("raro").GetProperty("a")[1].GetInt32());
        Assert.Equal(7, v.GetProperty("capture").GetProperty("otra").GetInt32());
        Assert.Equal("x", v.GetProperty("push").GetProperty("futuro").GetString());
        Assert.Equal(1, v.GetProperty("availability").GetProperty("mas").GetInt32());
        Assert.Equal("n", v.GetProperty("availability").GetProperty("remote_targets")[0].GetProperty("nota").GetString());
        Assert.True(v.GetProperty("services").GetProperty("gate").GetProperty("extra_svc").GetBoolean());
        Assert.Equal("C:/d", v.GetProperty("install").GetProperty("data_dir").GetString());
        // y una segunda vuelta es estable
        Assert.Equal(vuelta, DetectorConfig.Leer(vuelta).Serializar());
    }

    [Fact]
    public void Valores_PorDefecto_CuandoFaltanLasClaves()
    {
        var cfg = DetectorConfig.Leer("{}");
        Assert.Equal("127.0.0.1", cfg.ListenHost);
        Assert.Equal(8901, cfg.ListenPort);
        Assert.Equal(800, cfg.RingEvents);
        Assert.Equal(5_000_000, cfg.RingBytesBudget);
        Assert.Equal(3.0, cfg.ResourceInterval);
        Assert.Equal(15000, cfg.StoreMaxEvents);
        Assert.Equal(8.0, cfg.Push.TimeoutSeconds);
        Assert.False(cfg.Push.AllowInsecureHttp);
        Assert.Empty(cfg.Services);
    }

    [Fact]
    public void OpcionesCaptura_IncorporanLasIpsExtraDeLaRaiz()
    {
        var cfg = DetectorConfig.Leer("""{"extra_interfaces": ["10.1.1.1"], "capture": {"mode": "auto"}}""");
        Assert.Equal(new[] { "10.1.1.1" }, cfg.OpcionesCaptura().ExtraInterfaces);
        Assert.Equal("10.1.1.1", JsonDocument.Parse(cfg.Serializar()).RootElement.GetProperty("extra_interfaces")[0].GetString());
    }

    [Theory]
    [InlineData("""{"name": "n"}""")]
    [InlineData("""{"token": ""}""")]
    [InlineData("""{"token": "CHANGE_ME", "_comment_token": "conservar"}""")]
    public void TokenAusenteOPlantilla_SeGeneraYSePersisteSinImprimirlo(string json)
    {
        var ruta = Path.Combine(_tmp, "config.json");
        File.WriteAllText(ruta, json);
        var cfg = DetectorConfig.Cargar(ruta);
        var mensajes = new List<string>();

        Assert.True(cfg.AsegurarToken(ruta, mensajes.Add));

        Assert.True(cfg.Token.Length >= 40 && cfg.Token != "CHANGE_ME");
        Assert.DoesNotContain(mensajes, m => m.Contains(cfg.Token, StringComparison.Ordinal));
        var releido = DetectorConfig.Cargar(ruta);
        Assert.Equal(cfg.Token, releido.Token);
        Assert.Equal(json.Contains("_comment_token"), releido.Extra?.ContainsKey("_comment_token") == true);
        Assert.False(AsegurarOtraVez(releido, ruta));
    }

    private static bool AsegurarOtraVez(DetectorConfig cfg, string ruta) => cfg.AsegurarToken(ruta, _ => { });

    [Fact]
    public void TokenExistente_NoSeTocaNiSeReescribeElFichero()
    {
        var ruta = Path.Combine(_tmp, "config.json");
        File.WriteAllText(ruta, """{"token": "test-token-0001"}""");
        var antes = File.GetLastWriteTimeUtc(ruta);
        var cfg = DetectorConfig.Cargar(ruta);
        Assert.False(cfg.AsegurarToken(ruta, _ => { }));
        Assert.Equal("test-token-0001", cfg.Token);
        Assert.Equal("""{"token": "test-token-0001"}""", File.ReadAllText(ruta));
        Assert.Equal(antes, File.GetLastWriteTimeUtc(ruta));
    }

    [Fact]
    public void TokenQueNoSePuedePersistir_AvisaYSigueConUnoNuevo()
    {
        var ruta = Path.Combine(_tmp, "no_existe", "config.json");        // carpeta inexistente: Guardar falla
        var cfg = DetectorConfig.Leer("{}");
        var mensajes = new List<string>();
        Assert.True(cfg.AsegurarToken(ruta, mensajes.Add));
        Assert.False(string.IsNullOrEmpty(cfg.Token));
        Assert.Contains(mensajes, m => m.StartsWith("WARNING", StringComparison.Ordinal) && !m.Contains(cfg.Token, StringComparison.Ordinal));
    }
}
