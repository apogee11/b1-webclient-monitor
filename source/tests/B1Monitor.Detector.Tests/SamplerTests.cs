using System.Text.Json;
using B1Monitor.Contracts;
using B1Monitor.Detector.Core.Capture;
using B1Monitor.Detector.Core.Resources;
using B1Monitor.Detector.Tests.Support;

namespace B1Monitor.Detector.Tests;

/// <summary>A11: el muestreador .NET produce la misma muestra que resources.Sampler.sample() con instantáneas sintéticas.</summary>
public class SamplerTests
{
    private sealed class SoFalso : IProcessSnapshotProvider
    {
        public int Ncpu { get; set; }

        public Dictionary<int, ProcInfo> Procesos { get; set; } = new();

        public Dictionary<int, ProcRead?> Lecturas { get; set; } = new();

        public (long, long) Sys { get; set; }

        public (long, long) Mem { get; set; }

        public Dictionary<int, ProcInfo> ListProcesses() => Procesos;

        public ProcRead? Read(int pid) => Lecturas.GetValueOrDefault(pid);

        public (long Idle, long Total) SystemTimes() => Sys;

        public (long Total, long Used) Memory() => Mem;
    }

    private sealed class ConexionesFalsas : IConnectionTable
    {
        public Dictionary<int, IReadOnlySet<int>> Escucha { get; set; } = new();

        public List<int> Pids { get; set; } = new();

        public void Refresh(bool forzar = false)
        {
        }

        public bool IsListener(int puerto) => Escucha.ContainsKey(puerto);

        public (string?, int?) Owner(string ip, int puerto) => (null, null);

        public IReadOnlyDictionary<int, IReadOnlySet<int>> Listeners => Escucha;

        public IReadOnlyCollection<int> ConnectionPids => Pids;
    }

    private sealed class ContadoresFalsos : IServiceCounters
    {
        public Dictionary<string, (long, long, long)> Valores { get; set; } = new();

        public (long BytesIn, long BytesOut, long Responses) Get(string servicio) => Valores.GetValueOrDefault(servicio);
    }

    private sealed class Nulo : IEventSink
    {
        public long NewId() => 0;

        public void Publish(Evento evento)
        {
        }

        public void Broadcast(string tipo, object? carga)
        {
        }
    }

    public static IEnumerable<object[]> Escenarios() =>
        Directory.GetFiles(Path.Combine(RepoPaths.Golden, "resources"), "*.json").OrderBy(f => f)
            .Select(f => new object[] { Path.GetFileName(f) });

    [Theory]
    [MemberData(nameof(Escenarios))]
    public void MuestraIgualALaDelPython(string nombre)
    {
        var g = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(RepoPaths.Golden, "resources", nombre))).RootElement;
        var servicios = g.GetProperty("services").EnumerateObject().ToDictionary(
            s => s.Name,
            s => new ServicioCatalogo { Ports = s.Value.GetProperty("ports").EnumerateArray().Select(p => p.GetInt32()).ToList() });
        var so = new SoFalso { Ncpu = g.GetProperty("ncpu").GetInt32() };
        var sys0 = g.GetProperty("sys0");
        so.Sys = (sys0[0].GetInt64(), sys0[1].GetInt64());
        var con = new ConexionesFalsas();
        var cont = new ContadoresFalsos();
        var sampler = new Sampler(new Nulo(), servicios, con, cont, so, 2.0, () => g.GetProperty("t0").GetDouble());
        var steps = g.GetProperty("steps").EnumerateArray().ToList();
        var esperadas = g.GetProperty("samples").EnumerateArray().ToList();
        for (var i = 0; i < steps.Count; i++)
        {
            var st = steps[i];
            so.Procesos = st.GetProperty("procs").EnumerateObject().ToDictionary(
                p => int.Parse(p.Name), p => new ProcInfo(p.Value[0].GetInt32(), p.Value[1].GetInt32(), p.Value[2].GetString()!));
            so.Lecturas = st.GetProperty("reads").EnumerateObject().ToDictionary(
                p => int.Parse(p.Name),
                p => (ProcRead?)new ProcRead(p.Value.GetProperty("cpu").GetInt64(), p.Value.GetProperty("created").GetInt64(),
                    p.Value.GetProperty("ws").GetInt64(), p.Value.GetProperty("priv").GetInt64(), p.Value.GetProperty("handles").GetInt64(),
                    p.Value.GetProperty("io_r").GetInt64(), p.Value.GetProperty("io_w").GetInt64()));
            so.Sys = (st.GetProperty("sys")[0].GetInt64(), st.GetProperty("sys")[1].GetInt64());
            so.Mem = (st.GetProperty("mem")[0].GetInt64(), st.GetProperty("mem")[1].GetInt64());
            con.Escucha = st.GetProperty("listeners").EnumerateObject().ToDictionary(
                p => int.Parse(p.Name), p => (IReadOnlySet<int>)p.Value.EnumerateArray().Select(x => x.GetInt32()).ToHashSet());
            con.Pids = st.GetProperty("by_local").EnumerateArray().Select(x => x.GetInt32()).ToList();
            cont.Valores = st.GetProperty("svc_stats").EnumerateObject().ToDictionary(
                p => p.Name, p => (p.Value[0].GetInt64(), p.Value[1].GetInt64(), p.Value[2].GetInt64()));

            var muestra = sampler.Muestrear(st.GetProperty("t").GetDouble());

            var obtenido = ValorJson.Convertir(JsonDocument.Parse(JsonContrato.Serializar(muestra)).RootElement);
            var esperado = ValorJson.Convertir(esperadas[i]);
            Assert.True(CasiIguales(esperado, obtenido),
                $"{nombre} paso {i}:\nPython {esperadas[i].GetRawText()}\n.NET {JsonSerializer.Serialize(obtenido)}");
        }
    }

    /// <summary>
    /// Igualdad con tolerancia de una unidad del último decimal (0,011) en los reales: las sumas de CPU de un árbol de
    /// procesos se hacen en distinto orden (conjunto de Python vs HashSet) y pueden diferir en el último bit antes de redondear.
    /// </summary>
    private static bool CasiIguales(object? a, object? b)
    {
        if (a is IDictionary<string, object?> da && b is IDictionary<string, object?> db)
        {
            return da.Count == db.Count && da.All(kv => db.TryGetValue(kv.Key, out var o) && CasiIguales(kv.Value, o));
        }
        if (a is List<object?> la && b is List<object?> lb)
        {
            return la.Count == lb.Count && la.Zip(lb).All(p => CasiIguales(p.First, p.Second));
        }
        if (a is double or long && b is double or long)
        {
            return Math.Abs(Convert.ToDouble(a) - Convert.ToDouble(b)) <= 0.011;
        }
        return ValorJson.Iguales(a, b);
    }

    [Theory]
    [InlineData(0.125, 2, 0.12)]
    [InlineData(2.675, 2, 2.67)]
    [InlineData(0.5, 0, 0.0)]
    [InlineData(1.5, 0, 2.0)]
    [InlineData(2.5, 0, 2.0)]
    [InlineData(-1.5, 0, -2.0)]
    [InlineData(1234.5678, 1, 1234.6)]
    public void PyMath_RedondeaComoPython(double x, int nd, double esperado) => Assert.Equal(esperado, PyMath.Round(x, nd));
}
