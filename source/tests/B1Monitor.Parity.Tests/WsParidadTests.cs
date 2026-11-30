using System.Text.Json;
using B1Monitor.Detector.Core.Http;
using B1Monitor.Detector.Tests.Support;

namespace B1Monitor.Parity.Tests;

/// <summary>Paridad del parser WebSocket con los golden generados por <c>gen_ws.py</c> (Python real).</summary>
public class WsParidadTests
{
    private static string Dir => Path.Combine(RepoPaths.Golden, "ws");

    public static IEnumerable<object[]> Escenarios() =>
        Directory.GetFiles(Dir, "*.json").Order().Select(f => new object[] { Path.GetFileNameWithoutExtension(f) });

    [Theory]
    [MemberData(nameof(Escenarios))]
    public void EmiteLosMismosMensajesQuePython(string escenario)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(Dir, escenario + ".json")));
        var raiz = doc.RootElement;
        var entrada = Convert.FromHexString(raiz.GetProperty("entrada_hex").GetString()!);
        var maxBody = raiz.GetProperty("max_body").GetInt32();
        var deflate = raiz.GetProperty("deflate").GetBoolean();
        foreach (var corrida in raiz.GetProperty("corridas").EnumerateArray())
        {
            var modo = corrida.GetProperty("modo").GetString();
            var obtenidos = new List<(string Op, string Hex, long Size, string? Note, double Ts)>();
            var lado = new WebSocketSide(
                (op, p, size, note, ts) => obtenidos.Add((op, Convert.ToHexString(p).ToLowerInvariant(), size, note, ts)),
                maxBody,
                deflate);
            var pos = 0;
            var i = 0;
            foreach (var n in Tamanos(corrida.GetProperty("sizes"), entrada.Length))
            {
                lado.Feed(entrada.AsSpan(pos, n), i++ + 0.25);
                pos += n;
            }
            var esperados = corrida.GetProperty("mensajes").EnumerateArray().ToList();
            Assert.True(esperados.Count == obtenidos.Count, $"{escenario} [{modo}]: mensajes esperados {esperados.Count}, obtenidos {obtenidos.Count}");
            for (var k = 0; k < esperados.Count; k++)
            {
                var e = esperados[k];
                var o = obtenidos[k];
                var donde = $"{escenario} [{modo}] mensaje {k}";
                Assert.True(e.GetProperty("op").GetString() == o.Op, donde + ": op");
                Assert.True(e.GetProperty("payload_hex").GetString() == o.Hex, donde + ": payload");
                Assert.True(e.GetProperty("size").GetInt64() == o.Size, donde + ": size");
                Assert.True(e.GetProperty("note").GetString() == o.Note, donde + $": note ({o.Note})");
                Assert.True(e.GetProperty("ts").GetDouble() == o.Ts, donde + ": ts");
            }
        }
    }

    private static IEnumerable<int> Tamanos(JsonElement sizes, int total)
    {
        if (sizes.ValueKind == JsonValueKind.Number)
        {
            var fijo = sizes.GetInt32();
            if (total == 0)
            {
                yield return 0;
            }
            for (var pos = 0; pos < total; pos += fijo)
            {
                yield return Math.Min(fijo, total - pos);
            }
            yield break;
        }
        foreach (var n in sizes.EnumerateArray())
        {
            yield return n.GetInt32();
        }
    }

    [Fact]
    public void HayAlMenos25Escenarios() => Assert.True(Escenarios().Count() >= 25);
}
