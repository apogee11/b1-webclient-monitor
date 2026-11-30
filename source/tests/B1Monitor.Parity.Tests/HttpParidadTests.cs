using System.Security.Cryptography;
using System.Text.Json;
using B1Monitor.Detector.Core.Http;
using B1Monitor.Detector.Tests.Support;

namespace B1Monitor.Parity.Tests;

/// <summary>A2: el parser HTTP incremental .NET emite los mismos mensajes que el Python (golden de gen_http.py).</summary>
public class HttpParidadTests
{
    private static string Carpeta => Path.Combine(RepoPaths.Golden, "http");

    public static IEnumerable<object[]> Escenarios() =>
        Directory.GetFiles(Carpeta, "*.json").OrderBy(f => f, StringComparer.Ordinal).Select(f => new object[] { Path.GetFileNameWithoutExtension(f) });

    [Fact]
    public void HayAlMenosCuarentaEscenarios() => Assert.True(Escenarios().Count() >= 40);

    [Theory]
    [MemberData(nameof(Escenarios))]
    public void Escenario_ProduceLosMismosMensajesQuePython(string nombre)
    {
        using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Carpeta, nombre + ".json")));
        var raiz = doc.RootElement;
        var esPeticion = raiz.GetProperty("is_req").GetBoolean();
        var maxBody = raiz.GetProperty("max_body").GetInt32();
        var ops = raiz.GetProperty("ops").EnumerateArray().Select(o => (Tipo: o[0].GetString()!, Valor: o[1].ValueKind == JsonValueKind.Null ? null : o[1].GetString())).ToList();
        var deadAfter = raiz.GetProperty("dead_after").GetInt32();

        foreach (var modo in raiz.GetProperty("modes").EnumerateArray())
        {
            var etiqueta = $"{nombre} [{modo.GetProperty("mode").GetString()}]";
            var obtenidos = new List<HttpMsg>();
            byte[]? pendiente = null;
            HttpSide? lado = null;
            lado = new HttpSide(esPeticion, maxBody, m =>
            {
                obtenidos.Add(m);
                if (deadAfter > 0 && obtenidos.Count == deadAfter)
                {
                    lado!.Dead = true;
                    pendiente = lado.TakePending();
                }
            });
            foreach (var paso in modo.GetProperty("steps").EnumerateArray())
            {
                var op = ops[paso[0].GetInt32()];
                switch (op.Tipo)
                {
                    case "data":
                        lado.Feed(Convert.FromHexString(op.Valor!).AsSpan(paso[1].GetInt32(), paso[2].GetInt32()), paso[3].GetDouble());
                        break;
                    case "gap":
                        lado.Gap();
                        break;
                    case "close":
                        lado.Close(paso[1].GetDouble());
                        break;
                    default:
                        lado.MethodForRes = op.Valor;
                        break;
                }
            }
            Comparar(etiqueta, modo, obtenidos, pendiente, lado);
        }
    }

    private static void Comparar(string et, JsonElement modo, List<HttpMsg> obtenidos, byte[]? pendiente, HttpSide lado)
    {
        var esperados = modo.GetProperty("messages").EnumerateArray().ToList();
        Assert.True(esperados.Count == obtenidos.Count, $"{et}: nº de mensajes {obtenidos.Count}, esperado {esperados.Count}");
        for (var i = 0; i < esperados.Count; i++)
        {
            var e = esperados[i];
            var o = obtenidos[i];
            var m = $"{et} mensaje {i}";
            Assert.True(e.GetProperty("start").GetString() == o.Start, $"{m}: start '{o.Start}'");
            var hd = e.GetProperty("hdrs").EnumerateArray().Select(p => (p[0].GetString(), p[1].GetString())).ToList();
            Assert.True(hd.SequenceEqual(o.Hdrs.Select(h => ((string?)h.Key, (string?)h.Value))), $"{m}: cabeceras distintas");
            Assert.True(Convert.FromHexString(e.GetProperty("body").GetString()!).AsSpan().SequenceEqual(o.Body), $"{m}: cuerpo distinto");
            Assert.True(e.GetProperty("body_size").GetInt64() == o.BodySize, $"{m}: body_size {o.BodySize}");
            Assert.True(e.GetProperty("trunc").GetBoolean() == o.Trunc, $"{m}: trunc {o.Trunc}");
            Assert.True(Math.Abs(e.GetProperty("ts_start").GetDouble() - o.TsStart) < 1e-6, $"{m}: ts_start {o.TsStart}");
            Assert.True(Math.Abs(e.GetProperty("ts_end").GetDouble() - o.TsEnd) < 1e-6, $"{m}: ts_end {o.TsEnd}");

            var dec = e.GetProperty("decoded");
            var (raw, enc) = HttpBody.Decode(o.Body, o.Hdrs);
            Assert.True(dec.GetProperty("enc").GetString() == enc, $"{m}: enc '{enc}'");
            Assert.True(dec.GetProperty("len").GetInt32() == raw.Length, $"{m}: longitud descomprimida {raw.Length}");
            Assert.True(dec.GetProperty("sha256").GetString() == Convert.ToHexStringLower(SHA256.HashData(raw)), $"{m}: contenido descomprimido distinto");
            if (dec.GetProperty("hex").ValueKind == JsonValueKind.String)
            {
                Assert.True(dec.GetProperty("hex").GetString() == Convert.ToHexStringLower(raw), $"{m}: hex descomprimido distinto");
            }
        }

        Assert.True(modo.GetProperty("left_len").GetInt32() == lado.PendingLength, $"{et}: bytes pendientes {lado.PendingLength}");
        if (modo.GetProperty("left_hex").ValueKind == JsonValueKind.String)
        {
            Assert.True(modo.GetProperty("left_hex").GetString() == Convert.ToHexStringLower(lado.TakePending()), $"{et}: pendiente distinto");
        }
        if (modo.GetProperty("pending").ValueKind == JsonValueKind.String)
        {
            Assert.True(pendiente is not null && modo.GetProperty("pending").GetString() == Convert.ToHexStringLower(pendiente), $"{et}: pendiente al pasar a WebSocket distinto");
        }
    }
}
