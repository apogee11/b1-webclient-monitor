using System.Text.Json;
using B1Monitor.Contracts;
using B1Monitor.Detector.Core.Capture;
using B1Monitor.Detector.Core.Logs;
using B1Monitor.Detector.Tests.Support;

namespace B1Monitor.Detector.Tests;

/// <summary>A10: el observador del access log produce los mismos eventos que logtail.py (golden de gen_logtail.py).</summary>
public sealed class GateAccessLogWatcherTests : IDisposable
{
    private sealed class DestinoEnMemoria : IEventSink
    {
        private long _n;

        public List<Evento> Publicados { get; } = new();

        public long NewId() => ++_n;

        public void Publish(Evento evento) => Publicados.Add(evento.Clonar());

        public void Broadcast(string tipo, object? carga)
        {
        }
    }

    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "b1mon_log_" + Guid.NewGuid().ToString("N")[..8]);

    public GateAccessLogWatcherTests() => Directory.CreateDirectory(_tmp);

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

    private static string Dir => Path.Combine(RepoPaths.Golden, "logtail");

    private static object? Dyn(JsonElement e) => ValorJson.Convertir(e);

    [Fact]
    public void LineasSueltas_ProducenElMismoEvento()
    {
        var g = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Dir, "lineas.json"))).RootElement;
        var ahora = g.GetProperty("now").GetDouble();
        foreach (var caso in g.GetProperty("cases").EnumerateArray())
        {
            var destino = new DestinoEnMemoria();
            var w = new GateAccessLogWatcher(destino, _tmp, () => ahora);
            var linea = caso.GetProperty("line").GetString()!;
            w.ProcesarLinea(linea);
            var esperados = caso.GetProperty("events").EnumerateArray().ToList();
            Assert.Equal(esperados.Count, destino.Publicados.Count);
            for (var i = 0; i < esperados.Count; i++)
            {
                Assert.True(ValorJson.Iguales(Dyn(esperados[i]), destino.Publicados[i]),
                    $"Línea «{linea}»:\nPython {esperados[i].GetRawText()}\n.NET {JsonSerializer.Serialize(destino.Publicados[i])}");
            }
        }
    }

    public static IEnumerable<object[]> Escenarios() =>
        Directory.GetFiles(Dir, "*.json").Where(f => !f.EndsWith("lineas.json", StringComparison.Ordinal)).OrderBy(f => f)
            .Select(f => new object[] { Path.GetFileName(f) });

    [Theory]
    [MemberData(nameof(Escenarios))]
    public void Escenario_SiguiendoFicherosSinteticos(string nombre)
    {
        var g = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Dir, nombre))).RootElement;
        var ahora = g.GetProperty("now").GetDouble();
        var destino = new DestinoEnMemoria();
        var w = new GateAccessLogWatcher(destino, _tmp, () => ahora);
        var esperados = g.GetProperty("results").EnumerateArray().ToList();
        var escaneo = 0;
        var marca = 0;
        foreach (var paso in g.GetProperty("steps").EnumerateArray())
        {
            var op = paso.GetProperty("op").GetString();
            var ruta = paso.TryGetProperty("file", out var f) ? Path.Combine(_tmp, f.GetString()!) : "";
            switch (op)
            {
                case "write":
                    var bytes = System.Text.Encoding.UTF8.GetBytes(paso.GetProperty("text").GetString()!);
                    using (var fs = new FileStream(ruta, paso.TryGetProperty("mode", out var m) && m.GetString() == "w" ? FileMode.Create : FileMode.Append,
                               FileAccess.Write, FileShare.ReadWrite))
                    {
                        fs.Write(bytes);
                    }
                    File.SetLastWriteTimeUtc(ruta, DateTimeOffset.FromUnixTimeSeconds((long)ahora - 10).UtcDateTime);
                    break;
                case "mtime":
                    File.SetLastWriteTimeUtc(ruta, DateTimeOffset.FromUnixTimeSeconds((long)paso.GetProperty("epoch").GetDouble()).UtcDateTime);
                    break;
                case "scan":
                    w.Escanear();
                    var nuevos = destino.Publicados.Skip(marca).ToList();
                    marca = destino.Publicados.Count;
                    var esp = esperados[escaneo++].EnumerateArray().ToList();
                    Assert.Equal(esp.Count, nuevos.Count);
                    for (var i = 0; i < esp.Count; i++)
                    {
                        Assert.True(ValorJson.Iguales(Dyn(esp[i]), nuevos[i]),
                            $"{nombre} escaneo {escaneo}:\nPython {esp[i].GetRawText()}\n.NET {JsonSerializer.Serialize(nuevos[i])}");
                    }
                    break;
                default:
                    throw new InvalidOperationException(op);
            }
        }
    }

    [Fact]
    public void CarpetaInexistente_NoFalla()
    {
        var w = new GateAccessLogWatcher(new DestinoEnMemoria(), Path.Combine(_tmp, "no-existe"));
        w.Escanear();
        Assert.Equal(0, w.NumFicheros);
    }
}
