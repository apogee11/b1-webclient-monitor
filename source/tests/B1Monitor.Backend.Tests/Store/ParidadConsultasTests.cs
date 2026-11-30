using System.Text.Json;
using System.Text.Json.Nodes;
using B1Monitor.Backend.Core.Store;
using B1Monitor.Backend.Tests.Soporte;
using B1Monitor.Contracts;

namespace B1Monitor.Backend.Tests.Store;

/// <summary>
/// B3: las ~115 consultas del golden de <c>gen_backend_queries.py</c> (series, window, query_range, timeline) sobre la misma
/// BD sintética dan, con <c>now</c> fijo, el mismo JSON que el Python: mismas claves y en el mismo orden, mismos tipos
/// (entero o real), mismos valores (reales con tolerancia 1e-9; <c>elapsed_ms</c> se ignora) y los mismos errores.
/// </summary>
public class ParidadConsultasTests
{
    private static readonly string Dir = Path.Combine(RutasRepo.Golden, "backend_queries");

    private static JsonElement Leer(string nombre) => JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Dir, nombre))).RootElement;

    private static double? Real(JsonElement p, string clave) =>
        p.TryGetProperty(clave, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    private static int? Entero(JsonElement p, string clave) =>
        p.TryGetProperty(clave, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;

    private static string? Texto(JsonElement p, string clave) =>
        p.TryGetProperty(clave, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static Filters FiltrosDe(JsonElement p) =>
        Filters.DesdeQs(p.TryGetProperty("qs", out var qs)
            ? qs.EnumerateObject().ToDictionary(x => x.Name, x => x.Value.EnumerateArray().Select(y => y.GetString()!).ToArray())
            : []);

    private static object Ejecutar(EventStore es, string op, JsonElement p)
    {
        try
        {
            switch (op)
            {
                case "series":
                    return es.Series(p.GetProperty("from").GetDouble(), Real(p, "to"), Entero(p, "max_points"), Texto(p, "res"),
                        FiltrosDe(p), Real(p, "since"), AlmacenPrueba.Ahora);
                case "window":
                    return es.Window(Real(p, "ts"), Texto(p, "dir") ?? "back", Texto(p, "after"),
                        p.TryGetProperty("limit", out _) ? Entero(p, "limit") : 50, Real(p, "from_ts"), Real(p, "to_ts"),
                        FiltrosDe(p), Real(p, "scan_budget") ?? 0.4,
                        Texto(p, "total") is { } wt ? wt is "1" or "true" : null, Texto(p, "cols") ?? "full", AlmacenPrueba.Ahora);
                case "query_range":
                    return es.QueryRange(Real(p, "from_ts"), Real(p, "to_ts"), Texto(p, "service"), Entero(p, "status"),
                        Texto(p, "kind"), p.TryGetProperty("page", out _) ? Entero(p, "page") : 1,
                        p.TryGetProperty("page_size", out _) ? Entero(p, "page_size") : 50, Texto(p, "order") ?? "asc");
                default:
                    return es.TimelineBuckets(Real(p, "from_ts"), Real(p, "to_ts"),
                        p.TryGetProperty("resolution", out _) ? Entero(p, "resolution") : 60);
            }
        }
        catch (ConsultaInvalidaException e)
        {
            return new Dictionary<string, object?> { ["error"] = e.Message };
        }
    }

    private static JsonElement ComoJson(object resultado)
    {
        var nodo = JsonNode.Parse(JsonPython.Codificar(resultado))!;
        if (nodo is JsonObject o)
        {
            o.Remove("elapsed_ms");
        }
        return JsonSerializer.SerializeToElement(nodo);
    }

    private static bool EsReal(JsonElement n) => n.GetRawText().AsSpan().IndexOfAny('.', 'e', 'E') >= 0;

    /// <summary>Mismas claves en el mismo orden y mismo tipo numérico (entero o real) en todo el árbol.</summary>
    private static void AssertForma(JsonElement esperado, JsonElement actual, string ruta)
    {
        switch (esperado.ValueKind)
        {
            case JsonValueKind.Number:
                Assert.True(EsReal(esperado) == EsReal(actual), $"{ruta}: {esperado.GetRawText()} frente a {actual.GetRawText()}");
                break;
            case JsonValueKind.Array:
                foreach (var (x, y) in esperado.EnumerateArray().Zip(actual.EnumerateArray()))
                {
                    AssertForma(x, y, ruta + "[]");
                }
                break;
            case JsonValueKind.Object:
                Assert.True(esperado.EnumerateObject().Select(p => p.Name).SequenceEqual(actual.EnumerateObject().Select(p => p.Name)),
                    $"{ruta}: orden de claves {string.Join(",", esperado.EnumerateObject().Select(p => p.Name))} frente a {string.Join(",", actual.EnumerateObject().Select(p => p.Name))}");
                foreach (var p in esperado.EnumerateObject())
                {
                    AssertForma(p.Value, actual.GetProperty(p.Name), ruta + "." + p.Name);
                }
                break;
        }
    }

    [Fact]
    public void LasConsultasDanElMismoJsonQuePython()
    {
        var seq = Leer("secuencia.json");
        using var bd = new AlmacenPrueba(seq.GetProperty("now").GetDouble(), seq.GetProperty("retention").GetDouble());
        var lote = new List<(Evento, string?, long?)>();
        foreach (var x in seq.GetProperty("items").EnumerateArray())
        {
            lote.Add((JsonSerializer.Deserialize<Evento>(x.GetProperty("ev").GetRawText())!, x.GetProperty("detector").GetString(),
                x.GetProperty("local_id").GetInt64()));
            if (lote.Count == 500)
            {
                bd.Store.PutMany(lote);
                lote.Clear();
            }
        }
        bd.Store.PutMany(lote);

        var consultas = Leer("consultas.json").EnumerateArray().ToList();
        var resultados = Leer("resultados.json").EnumerateArray().ToList();
        Assert.Equal(resultados.Count, consultas.Count);
        Assert.True(consultas.Count >= 100, "el golden debe llevar ~100 consultas");
        for (var i = 0; i < consultas.Count; i++)
        {
            var nombre = consultas[i].GetProperty("name").GetString()!;
            Assert.Equal(nombre, resultados[i].GetProperty("name").GetString());
            var esperado = resultados[i].GetProperty("result");
            var actual = ComoJson(Ejecutar(bd.Store, consultas[i].GetProperty("op").GetString()!, consultas[i].GetProperty("params")));
            try
            {
                AlmacenPrueba.AssertJsonIgual(esperado, actual, nombre);
                AssertForma(esperado, actual, nombre);
            }
            catch (Xunit.Sdk.XunitException e)
            {
                throw new Xunit.Sdk.XunitException($"consulta '{nombre}': {e.Message}");
            }
        }
    }
}
