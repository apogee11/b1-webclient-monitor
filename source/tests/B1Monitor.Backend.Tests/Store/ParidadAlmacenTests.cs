using System.Diagnostics;
using System.Text.Json;
using B1Monitor.Backend.Core.Store;
using B1Monitor.Backend.Tests.Soporte;
using B1Monitor.Contracts;

namespace B1Monitor.Backend.Tests.Store;

/// <summary>
/// B2: la misma secuencia de lotes que el Python (golden de gen_backend_store.py) deja las mismas filas en <c>events</c> y
/// <c>agg_*</c>; una BD creada por Python se abre y se sigue usando; y Python abre y reconoce una BD escrita por .NET.
/// </summary>
public class ParidadAlmacenTests
{
    private static readonly string Dir = Path.Combine(RutasRepo.Golden, "backend_store");

    private static JsonElement Leer(string nombre) =>
        JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Dir, nombre))).RootElement;

    private static List<List<(Evento Ev, string? Det, long? Lid)>> Secuencia()
    {
        var lotes = new List<List<(Evento, string?, long?)>>();
        foreach (var b in Leer("secuencia.json").GetProperty("batches").EnumerateArray())
        {
            lotes.Add(b.EnumerateArray().Select(x => (
                JsonSerializer.Deserialize<Evento>(x.GetProperty("ev").GetRawText())!,
                x.GetProperty("detector").ValueKind == JsonValueKind.Null ? null : x.GetProperty("detector").GetString(),
                x.GetProperty("local_id").ValueKind == JsonValueKind.Null ? (long?)null : x.GetProperty("local_id").GetInt64())).ToList());
        }
        return lotes;
    }

    private static double Ahora => Leer("secuencia.json").GetProperty("now").GetDouble();

    /// <summary>Última versión de cada identidad (detector, local_id): lo que debe quedar en la BD al final.</summary>
    private static List<List<(Evento Ev, string? Det, long? Lid)>> Finales() =>
        Secuencia().SelectMany(b => b).Where(x => !string.IsNullOrEmpty(x.Det) && x.Lid is not null)
            .GroupBy(x => (x.Det, x.Lid)).Select(g => new List<(Evento, string?, long?)> { g.Last() }).ToList();

    private static void AssertTablasIguales(JsonElement esperado, JsonElement actual)
    {
        foreach (var p in esperado.EnumerateObject())
        {
            AlmacenPrueba.AssertJsonIgual(p.Value, actual.GetProperty(p.Name), p.Name);
        }
    }

    [Fact]
    public void LaMismaSecuenciaDaLosMismosResultadosYTablas()
    {
        using var bd = new AlmacenPrueba(Ahora);
        var res = Leer("resultados.json").GetProperty("results").EnumerateArray().ToList();
        var lotes = Secuencia();
        Assert.Equal(res.Count, lotes.Count);
        for (var i = 0; i < lotes.Count; i++)
        {
            var obtenido = bd.Store.PutMany(lotes[i]);
            var esperado = res[i].EnumerateArray().ToList();
            Assert.Equal(esperado.Count, obtenido.Count);
            for (var j = 0; j < esperado.Count; j++)
            {
                var e = esperado[j];
                Assert.Equal((e[0].GetInt64(), e[1].GetInt64(), e[2].GetString()),
                    (obtenido[j].Id, obtenido[j].Rev, obtenido[j].EstadoTexto));
            }
        }
        bd.Store.Dispose();
        var actual = JsonSerializer.SerializeToElement(AlmacenPrueba.VolcarTablas(bd.Ruta));
        var golden = Leer("tablas.json");
        AssertTablasIguales(golden, actual);
        // el `data` es byte a byte el del Python (float con su repr, sin escapar el no-ASCII)
        var rawEsperado = golden.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("data_raw").GetString()).ToList();
        var rawActual = actual.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("data_raw").GetString()).ToList();
        Assert.Equal(rawEsperado, rawActual);
    }

    [Fact]
    public void SeAbreUnaBdCreadaPorPythonYSeSigueUsando()
    {
        using var bd = new AlmacenPrueba(Ahora);
        bd.Store.Dispose();
        File.Copy(Path.Combine(Dir, "py_created.sqlite"), bd.Ruta, true);
        bd.Reabrir();
        var golden = Leer("tablas.json");
        var n = golden.GetProperty("events").GetArrayLength();
        Assert.Null(bd.Store.Migrado);
        Assert.Equal(n, bd.Store.Count());
        Assert.Equal(n, bd.Store.MaxId());
        var g1 = golden.GetProperty("events")[0];
        var ev1 = bd.Store.Get(1)!;
        Assert.Equal(g1.GetProperty("trace").GetString(), ev1.Texto("trace"));
        Assert.Equal(g1.GetProperty("service").GetString(), ev1.Service);
        var exp = bd.Store.ExportRecent(5);
        Assert.Equal(new long[] { n - 4, n - 3, n - 2, n - 1, n }, exp.Select(e => e.Id!.Value));
        // reenviar lo último de cada identidad: todo reenvío idéntico (mismo `data`, mismas columnas), sin tocar agregados
        var ids = golden.GetProperty("events").EnumerateArray().Where(e => e.GetProperty("detector").ValueKind != JsonValueKind.Null)
            .ToDictionary(e => (e.GetProperty("detector").GetString(), e.GetProperty("detector_local_id").GetInt64()),
                e => (e.GetProperty("id").GetInt64(), e.GetProperty("rev").GetInt64()));
        foreach (var lote in Finales())
        {
            var r = bd.Store.PutMany(lote)[0];
            Assert.Equal(EstadoPut.Duplicado, r.Estado);
            Assert.Equal(ids[(lote[0].Det!, lote[0].Lid!.Value)], (r.Id, r.Rev));
        }
        bd.Store.Dispose();
        AssertTablasIguales(golden, JsonSerializer.SerializeToElement(AlmacenPrueba.VolcarTablas(bd.Ruta)));
        // y se puede seguir escribiendo: id nuevo consecutivo
        bd.Reabrir();
        var nuevo = bd.Store.PutMany(new[] { (AlmacenPrueba.Http(9999, Ahora - 5), (string?)"det-z", (long?)1) })[0];
        Assert.Equal((n + 1, 1L, EstadoPut.Nuevo), (nuevo.Id, nuevo.Rev, nuevo.Estado));
    }
}
