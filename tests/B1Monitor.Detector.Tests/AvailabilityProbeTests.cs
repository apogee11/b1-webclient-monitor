using System.Text.Json;
using B1Monitor.Contracts;
using B1Monitor.Detector.Core.Availability;
using B1Monitor.Detector.Tests.Support;

namespace B1Monitor.Detector.Tests;

/// <summary>A9: la sonda .NET sigue, ciclo a ciclo, lo mismo que avail.py (golden de gen_avail.py), más casos propios.</summary>
public class AvailabilityProbeTests
{
    private sealed class TablaFalsa : IListenTable
    {
        public HashSet<int>? Puertos { get; set; }

        public HashSet<int>? PuertosEnEscucha() => Puertos;
    }

    private sealed class ConectorFalso : IRemoteConnector
    {
        public HashSet<string> Vivos { get; set; } = new();

        public bool Conectar(string host, int puerto, TimeSpan espera) => Vivos.Contains($"{host}:{puerto}");
    }

    public static IEnumerable<object[]> Escenarios() =>
        Directory.GetFiles(Path.Combine(RepoPaths.Golden, "avail"), "*.json").OrderBy(f => f).Select(f => new object[] { Path.GetFileName(f) });

    private static AvailabilityOptions Opciones(JsonElement cfg)
    {
        var o = new AvailabilityOptions();
        if (!cfg.TryGetProperty("availability", out var a))
        {
            return o;
        }
        if (a.TryGetProperty("interval_seconds", out var i))
        {
            o.IntervalSeconds = i.GetDouble();
        }
        if (a.TryGetProperty("confirm_failures", out var c))
        {
            o.ConfirmFailures = c.GetInt32();
        }
        if (a.TryGetProperty("remote_targets", out var rt))
        {
            foreach (var r in rt.EnumerateArray())
            {
                // el Python descarta las entradas incompletas o con puerto no numérico; aquí llegan ya con tipos correctos
                if (!r.TryGetProperty("service", out var s) || !r.TryGetProperty("host", out var h) || !r.TryGetProperty("port", out var p)
                    || p.ValueKind != JsonValueKind.Number)
                {
                    continue;
                }
                o.RemoteTargets.Add(new RemoteTarget
                {
                    Service = s.GetString()!, Host = h.GetString()!, Port = p.GetInt32(),
                    Label = r.TryGetProperty("label", out var l) ? l.GetString() : null,
                });
            }
        }
        return o;
    }

    private static Dictionary<string, ServicioCatalogo> Servicios(JsonElement cfg)
    {
        var d = new Dictionary<string, ServicioCatalogo>();
        foreach (var s in cfg.GetProperty("services").EnumerateObject().Where(s => s.Value.ValueKind == JsonValueKind.Object))
        {
            d[s.Name] = JsonContrato.Leer<ServicioCatalogo>(System.Text.Encoding.UTF8.GetBytes(s.Value.GetRawText()))!;
        }
        return d;
    }

    [Theory]
    [MemberData(nameof(Escenarios))]
    public void ReproduceElSnapshotDelPythonEnCadaCiclo(string nombre)
    {
        var g = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(RepoPaths.Golden, "avail", nombre))).RootElement;
        var tabla = new TablaFalsa();
        var conector = new ConectorFalso();
        double ahora = 0;
        var sonda = new AvailabilityProbe(Opciones(g.GetProperty("config")), Servicios(g.GetProperty("config")), tabla, conector, () => ahora);
        var cycles = g.GetProperty("cycles").EnumerateArray().ToList();
        var snaps = g.GetProperty("snapshots").EnumerateArray().ToList();
        Comparar(snaps[0], sonda.Snapshot(), nombre + " inicial");
        for (var i = 0; i < cycles.Count; i++)
        {
            var c = cycles[i];
            ahora = c.GetProperty("t").GetDouble();
            tabla.Puertos = c.GetProperty("listening").ValueKind == JsonValueKind.Null
                ? null
                : c.GetProperty("listening").EnumerateArray().Select(x => x.GetInt32()).ToHashSet();
            conector.Vivos = c.TryGetProperty("remote_up", out var ru) ? ru.EnumerateArray().Select(x => x.GetString()!).ToHashSet() : new();
            sonda.SondearUnaVez();
            Comparar(snaps[i + 1], sonda.Snapshot(), $"{nombre} ciclo {i}");
        }
    }

    private static void Comparar(JsonElement esperado, AvailSnapshot? actual, string ctx)
    {
        if (esperado.ValueKind == JsonValueKind.Null)
        {
            Assert.Null(actual);
            return;
        }
        Assert.NotNull(actual);
        var a = ValorJson.Convertir(JsonDocument.Parse(JsonContrato.Serializar(actual)).RootElement);
        Assert.True(ValorJson.Iguales(ValorJson.Convertir(esperado), a), $"{ctx}: snapshot distinto.\nPython: {esperado.GetRawText()}\n.NET: {JsonSerializer.Serialize(a)}");
    }

    [Fact]
    public void SinCiclos_SnapshotEsNull_YProbeFalseSeIgnora()
    {
        var servicios = new Dictionary<string, ServicioCatalogo>
        {
            ["sld"] = new() { Ports = { 40000 }, Probe = false },
            ["tcli"] = new() { Ports = { 9902 } },
        };
        var sonda = new AvailabilityProbe(new AvailabilityOptions(), servicios, new TablaFalsa { Puertos = new() { 9902 } }, new ConectorFalso());
        Assert.Null(sonda.Snapshot());
        Assert.Equal(1, sonda.NumObjetivos);
    }

    [Fact]
    public void HiloEnSegundoPlano_SondeaYSePara()
    {
        var servicios = new Dictionary<string, ServicioCatalogo> { ["tcli"] = new() { Ports = { 9902 } } };
        using var sonda = new AvailabilityProbe(new AvailabilityOptions { IntervalSeconds = 1 }, servicios,
            new TablaFalsa { Puertos = new() { 9902 } }, new ConectorFalso());
        sonda.Iniciar();
        var limite = DateTime.UtcNow.AddSeconds(5);
        while (sonda.Snapshot() is null && DateTime.UtcNow < limite)
        {
            Thread.Sleep(50);
        }
        sonda.Detener();
        Assert.True(sonda.Snapshot()!.Targets.Single().Up);
    }
}
