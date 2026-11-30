using B1Monitor.Backend.Core;

namespace B1Monitor.Backend.Tests.Ajustes;

/// <summary>B1: resolución de tokens (hash SHA-256, tiempo constante) desde la tabla y desde el topology.json heredado.</summary>
public class DetectorRegistryTests : IDisposable
{
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "b1mon_reg_" + Guid.NewGuid().ToString("N")[..8]);

    public DetectorRegistryTests() => Directory.CreateDirectory(_tmp);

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

    private string Topologia(string json)
    {
        var ruta = Path.Combine(_tmp, "topology.json");
        File.WriteAllText(ruta, json);
        return ruta;
    }

    [Fact]
    public void ResuelveTokensDeLaTopologiaHeredada()
    {
        var r = new DetectorRegistry(Topologia("""[{"name":"b","token":"test-token-0002"},{"name":"a","token":"test-token-0001"}]"""));
        Assert.Equal("a", r.Resolver("test-token-0001"));
        Assert.Equal("b", r.Resolver("test-token-0002"));
        Assert.Null(r.Resolver("test-token-0003"));
        Assert.Null(r.Resolver(""));
        Assert.Null(r.Resolver(null));
        Assert.Equal(["a", "b"], r.Nombres());
    }

    [Fact]
    public void ResuelveTokensDeLaTablaPorHash()
    {
        var r = new DetectorRegistry(null, () => [new DetectorRegistrado("srv", DetectorRegistry.HashDeToken("test-token-0009"), DetectorRegistry.OrigenBd)]);
        Assert.Equal("srv", r.Resolver("test-token-0009"));
        Assert.Null(r.Resolver("test-token-0008"));
    }

    [Fact]
    public void UnaEntradaInvalidaSeAvisaSinVolcarValores()
    {
        var avisos = new List<string>();
        var r = new DetectorRegistry(Topologia("""[{"name":"x"},{"token":"test-token-secreto"},5,{"name":"ok","token":"test-token-0001"}]"""),
            aviso: avisos.Add);
        Assert.Equal(["ok"], r.Nombres());
        Assert.Equal(3, avisos.Count);
        Assert.DoesNotContain(avisos, a => a.Contains("test-token", StringComparison.Ordinal));
        Assert.Contains(avisos, a => a.Contains("keys present: token", StringComparison.Ordinal));
    }

    [Fact]
    public void FicheroAusenteVacioYCorruptoSeConservaLoAnterior()
    {
        var ruta = Topologia("""[{"name":"a","token":"test-token-0001"}]""");
        var r = new DetectorRegistry(ruta);
        File.WriteAllText(ruta, "{roto");
        r.Recargar();
        Assert.Equal("a", r.Resolver("test-token-0001"));
        File.Delete(ruta);
        r.Recargar();
        Assert.Empty(r.Nombres());
        Assert.Null(r.Resolver("test-token-0001"));
    }

    [Fact]
    public void LaTopologiaYLaTablaConviven()
    {
        var r = new DetectorRegistry(Topologia("""[{"name":"viejo","token":"test-token-0001"}]"""),
            () => [new DetectorRegistrado("nuevo", DetectorRegistry.HashDeToken("test-token-0002"), DetectorRegistry.OrigenBd)]);
        Assert.Equal("viejo", r.Resolver("test-token-0001"));
        Assert.Equal("nuevo", r.Resolver("test-token-0002"));
        Assert.Equal(["nuevo", "viejo"], r.Nombres());
    }
}
