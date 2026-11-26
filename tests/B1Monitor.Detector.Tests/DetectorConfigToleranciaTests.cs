using System.Text.Json;
using B1Monitor.Detector.Core.Config;
using B1Monitor.Detector.Core.Push;
using B1Monitor.Detector.Tests.Support;

namespace B1Monitor.Detector.Tests;

/// <summary>El <c>config.json</c> se lee como lo haría Python: <c>null</c> en una sección = valores por defecto y números como <c>int()</c>/<c>float()</c>.</summary>
public sealed class DetectorConfigToleranciaTests : IDisposable
{
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "b1mon_tol_" + Guid.NewGuid().ToString("N")[..8]);

    public DetectorConfigToleranciaTests() => Directory.CreateDirectory(_tmp);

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

    [Theory]
    [InlineData("push")]
    [InlineData("availability")]
    [InlineData("capture")]
    [InlineData("services")]
    public void SeccionNull_EquivaleALosValoresPorDefecto(string seccion)
    {
        var cfg = DetectorConfig.Leer($$"""{ "{{seccion}}": null }""");

        Assert.NotNull(cfg.Push);
        Assert.NotNull(cfg.Availability);
        Assert.NotNull(cfg.Capture);
        Assert.NotNull(cfg.Services);
        Assert.Equal(500, cfg.Push.BatchMaxEvents);
        Assert.Equal(5.0, cfg.Availability.IntervalSeconds);
        Assert.Equal("auto", cfg.Capture.Mode);
        Assert.Empty(cfg.Services);
    }

    [Fact]
    public void PushNull_NoRompeAlCrearElPusher()
    {
        var cfg = DetectorConfig.Leer("""{ "push": null }""");
        using var almacen = new B1Monitor.Detector.Core.Store.EventStore(Path.Combine(_tmp, "d.sqlite"), 100);

        using var pusher = new Pusher("det", almacen, "token", cfg.Services, cfg.Push, "1.0");

        Assert.False(pusher.Habilitado);
    }

    [Fact]
    public void Numeros_AceptanEnterosDecimalesYCadenasComoPython()
    {
        var cfg = DetectorConfig.Leer("""
            {
              "listen_port": "8905",
              "ring_events": 800.0,
              "ring_bytes_budget": "5000000",
              "resource_interval": "2",
              "push": { "batch_max_events": 500.0, "interval_seconds": "2", "timeout_seconds": 8 },
              "availability": {
                "interval_seconds": "5", "confirm_failures": "3", "connect_timeout_seconds": 2,
                "remote_targets": [ { "service": "servicelayer", "host": "10.0.0.5", "port": "50000" } ]
              }
            }
            """);

        Assert.Equal(8905, cfg.ListenPort);
        Assert.Equal(800, cfg.RingEvents);
        Assert.Equal(5_000_000, cfg.RingBytesBudget);
        Assert.Equal(2.0, cfg.ResourceInterval);
        Assert.Equal(500, cfg.Push.BatchMaxEvents);
        Assert.Equal(2.0, cfg.Push.IntervalSeconds);
        Assert.Equal(8.0, cfg.Push.TimeoutSeconds);
        Assert.Equal(5.0, cfg.Availability.IntervalSeconds);
        Assert.Equal(3, cfg.Availability.ConfirmFailures);
        Assert.Equal(2.0, cfg.Availability.ConnectTimeoutSeconds);
        Assert.Equal(50000, Assert.Single(cfg.Availability.RemoteTargets).Port);
    }

    [Fact]
    public void Numeros_EnteroConDecimales_SeTrunca_ComoInt()
    {
        var cfg = DetectorConfig.Leer("""{ "push": { "batch_max_events": 2.9 } }""");

        Assert.Equal(2, cfg.Push.BatchMaxEvents);
    }

    [Theory]
    [InlineData("""{ "ring_events": "abc" }""")]
    [InlineData("""{ "ring_events": "2.5" }""")]
    [InlineData("""{ "ring_events": true }""")]
    [InlineData("""{ "ring_events": 99999999999 }""")]
    public void Numeros_NoNumericos_SiguenFallando_ConJsonException(string json) =>
        Assert.Throws<JsonException>(() => DetectorConfig.Leer(json));

    [Fact]
    public void Reescribir_ConservaClavesDesconocidas_YEscribeNumerosNormales()
    {
        var cfg = DetectorConfig.Leer("""
            { "_comment": "hola", "push": { "batch_max_events": "300", "clave_rara": { "a": 1 } }, "availability": null }
            """);

        var salida = JsonDocument.Parse(cfg.Serializar()).RootElement;

        Assert.Equal("hola", salida.GetProperty("_comment").GetString());
        Assert.Equal(300, salida.GetProperty("push").GetProperty("batch_max_events").GetInt32());
        Assert.Equal(1, salida.GetProperty("push").GetProperty("clave_rara").GetProperty("a").GetInt32());
        Assert.Equal(5.0, salida.GetProperty("availability").GetProperty("interval_seconds").GetDouble());
    }
}
