using System.Text.Json;
using B1Monitor.Contracts;
using B1Monitor.Detector.Core.Capture;
using B1Monitor.Detector.Tests.Support;

namespace B1Monitor.Parity.Tests;

/// <summary>A6: reproduciendo cada escenario de paquetes, el motor .NET publica los mismos eventos que engine.Engine (golden de gen_engine.py).</summary>
public class MotorParidadTests
{
    private sealed class ConexionesFalsas(Dictionary<int, IReadOnlySet<int>> escucha, Dictionary<(string, int), (string, int)> duenos) : IConnectionTable
    {
        public void Refresh(bool forzar = false)
        {
        }

        public bool IsListener(int puerto) => escucha.ContainsKey(puerto);

        public (string? Etiqueta, int? Pid) Owner(string ip, int puerto) =>
            duenos.TryGetValue((ip, puerto), out var d) ? (d.Item1, d.Item2) : (null, null);

        public IReadOnlyDictionary<int, IReadOnlySet<int>> Listeners => escucha;

        public IReadOnlyCollection<int> ConnectionPids => Array.Empty<int>();
    }

    private sealed class DestinoGrabador : IEventSink
    {
        private long _n;

        public List<(long Id, Evento Ev)> Publicados { get; } = new();

        public long NewId() => ++_n;

        public void Publish(Evento evento) => Publicados.Add((evento.Entero("id")!.Value, evento.Clonar()));

        public void Broadcast(string tipo, object? carga)
        {
        }

        public List<Evento> Finales()
        {
            var orden = new List<long>();
            var ultimo = new Dictionary<long, Evento>();
            foreach (var (id, ev) in Publicados)
            {
                if (!ultimo.ContainsKey(id))
                {
                    orden.Add(id);
                }
                ultimo[id] = ev;
            }
            return orden.Select(i => ultimo[i]).ToList();
        }
    }

    public static IEnumerable<object[]> Escenarios() =>
        Directory.GetFiles(Path.Combine(RepoPaths.Golden, "engine"), "*.events.json").OrderBy(f => f)
            .Select(f => new object[] { Path.GetFileName(f)[..^".events.json".Length] });

    [Theory]
    [MemberData(nameof(Escenarios))]
    public void ReproduceLosEventosDelPython(string nombre)
    {
        var meta = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(RepoPaths.Golden, "packets", nombre + ".meta.json"))).RootElement;
        var esperado = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(RepoPaths.Golden, "engine", nombre + ".events.json"))).RootElement;

        var opciones = new FlowEngineOptions { MaxBodyBytes = meta.GetProperty("max_body_bytes").GetInt32() };
        foreach (var s in meta.GetProperty("services").EnumerateObject())
        {
            opciones.Services[s.Name] = new ServicioCatalogo
            {
                Ports = s.Value.GetProperty("ports").EnumerateArray().Select(p => p.GetInt32()).ToList(),
                Proto = s.Value.GetProperty("proto").GetString(),
            };
        }
        var escucha = meta.GetProperty("listeners").EnumerateArray().ToDictionary(p => p.GetInt32(), _ => (IReadOnlySet<int>)new HashSet<int>());
        var duenos = meta.GetProperty("owners").EnumerateObject().ToDictionary(
            o => (o.Name[..o.Name.LastIndexOf(':')], int.Parse(o.Name[(o.Name.LastIndexOf(':') + 1)..])),
            o => (o.Value[0].GetString()!, o.Value[1].GetInt32()));
        var destino = new DestinoGrabador();
        var motor = new FlowEngine(opciones, destino, new ConexionesFalsas(escucha, duenos));
        motor.FijarIpsLocales(meta.GetProperty("local_ips").EnumerateArray().Select(x => x.GetString()!));

        var ultimo = 0.0;
        foreach (var linea in File.ReadLines(Path.Combine(RepoPaths.Golden, "packets", nombre + ".packets.jsonl")))
        {
            using var fila = JsonDocument.Parse(linea);
            ultimo = fila.RootElement.GetProperty("t").GetDouble();
            motor.Packet(ultimo, Convert.FromHexString(fila.RootElement.GetProperty("hex").GetString()!));
        }
        motor.Housekeeping(ultimo + 2);
        motor.Housekeeping(ultimo + 700);

        var st = esperado.GetProperty("stats");
        Assert.Equal(st.GetProperty("packets").GetInt64(), motor.Paquetes);
        Assert.Equal(st.GetProperty("matched").GetInt64(), motor.Coincidentes);
        Assert.Equal(st.GetProperty("gaps").GetInt64(), motor.Huecos);
        Assert.Equal(st.GetProperty("errors").GetInt64(), motor.Errores);
        Assert.Equal(0, motor.NumFlujos);
        Assert.Equal(esperado.GetProperty("flows_open").GetInt32(), motor.NumFlujos);
        foreach (var s in esperado.GetProperty("svc_stats").EnumerateObject())
        {
            var (i, o, r) = motor.Get(s.Name);
            Assert.Equal((s.Value[0].GetInt64(), s.Value[1].GetInt64(), s.Value[2].GetInt64()), (i, o, r));
        }

        var publicaciones = esperado.GetProperty("publications").EnumerateArray().Select(p => (p[0].GetInt64(), p[1].GetString())).ToList();
        Assert.Equal(publicaciones, destino.Publicados.Select(p => (p.Id, p.Ev.State)).ToList());

        var finalesEsperados = esperado.GetProperty("events").EnumerateArray().ToList();
        var finales = destino.Finales();
        Assert.Equal(finalesEsperados.Count, finales.Count);
        for (var i = 0; i < finales.Count; i++)
        {
            var e = ValorJson.Convertir(finalesEsperados[i]);
            Assert.True(ValorJson.Iguales(e, finales[i]),
                $"{nombre} evento {i} (id {finales[i].Id}) difiere.\nPython: {finalesEsperados[i].GetRawText()[..Math.Min(1500, finalesEsperados[i].GetRawText().Length)]}\n" +
                $".NET: {JsonSerializer.Serialize(finales[i])[..Math.Min(1500, JsonSerializer.Serialize(finales[i]).Length)]}");
        }
    }
}
