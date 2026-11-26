using System.Text.Json;
using B1Monitor.Backend.Core;
using B1Monitor.Backend.Core.Store;
using B1Monitor.Backend.Tests.Soporte;
using B1Monitor.Backend.Tests.Store;
using B1Monitor.Contracts;

namespace B1Monitor.Backend.Tests.Agregador;

/// <summary>B8: el agregador y el canal SSE <c>full</c> reproducen a <c>aggregator.py</c> (golden de gen_backend_sse.py) y los casos de TestAggregator.</summary>
public class AgregadorTests : IDisposable
{
    private const double Ahora = 1_800_000_000.0;
    private readonly AlmacenPrueba _bd = new();

    public void Dispose()
    {
        _bd.Store.Dispose();
        _bd.Dispose();
    }

    private Aggregator Crear(int ring = 8, AlmacenPrueba? bd = null) =>
        new(new AggregatorOptions { RingEvents = ring, FullFlushInterval = 3600, PersistIntervalSeconds = 3600 },
            (bd ?? _bd).Store, () => Ahora);

    private static JsonElement Golden(string nombre) =>
        JsonDocument.Parse(File.ReadAllBytes(Path.Combine(RutasRepo.Golden, "sse", nombre))).RootElement;

    private static object? Dinamico(object? v) => ValorJson.Convertir(JsonDocument.Parse(JsonPython.Codificar(v)).RootElement);

    private static void Igual(JsonElement esperado, object? actual, string ctx) =>
        Assert.True(ValorJson.Iguales(ValorJson.Convertir(esperado), Dinamico(actual)),
            $"{ctx}: esperado {esperado.GetRawText()} pero fue {JsonPython.Codificar(actual)}");

    private static Evento ComoEvento(JsonElement e) => JsonContrato.Leer<Evento>(System.Text.Encoding.UTF8.GetBytes(e.GetRawText()))!;

    [Fact]
    public async Task ReproduceAlPython()
    {
        var secuencia = Golden("secuencia.json").GetProperty("pasos").EnumerateArray().ToList();
        var esperado = Golden("resultados.json");
        using var agg = Crear();
        var sus = agg.SuscribirFull();
        Igual(esperado.GetProperty("schema"), sus.Schema, "schema");
        Igual(esperado.GetProperty("snapshot_inicial").GetProperty("filas"), sus.Filas, "snapshot inicial");
        var pasos = esperado.GetProperty("pasos").EnumerateArray().ToList();
        for (var i = 0; i < secuencia.Count; i++)
        {
            var p = secuencia[i];
            var eventos = p.GetProperty("events").EnumerateArray().Select(e => (object?)ComoEvento(e)).ToList();
            var recursos = p.GetProperty("res").EnumerateArray().Select(e => e.Clone()).ToList();
            JsonElement? avail = p.GetProperty("avail").ValueKind == JsonValueKind.Null ? null : p.GetProperty("avail").Clone();
            var (nEv, nRes) = agg.IngestPush(p.GetProperty("det").GetString()!, eventos, recursos, avail);
            agg.FlushFull();
            var e = pasos[i];
            var ctx = e.GetProperty("nombre").GetString()!;
            Assert.Equal(e.GetProperty("devuelto")[0].GetInt32(), nEv);
            Assert.Equal(e.GetProperty("devuelto")[1].GetInt32(), nRes);
            var pack = e.GetProperty("pack");
            if (pack.ValueKind == JsonValueKind.Null)
            {
                Assert.False(sus.Cola.TryRead(out _), ctx + ": no debía haber paquete");
            }
            else
            {
                Assert.True(sus.Cola.TryRead(out var obtenido), ctx + ": faltaba el paquete");
                var d = obtenido!.ComoDiccionario();
                d.Remove("t");
                Assert.Equal(pack.EnumerateObject().Select(x => x.Name), d.Keys);
                Igual(pack, d, ctx + " pack");
            }
            Igual(e.GetProperty("ring"), agg.RingValores(), ctx + " ring");
            Assert.Equal(e.GetProperty("total").GetInt64(), agg.Total);
            Assert.Equal(e.GetProperty("bytes").GetInt64(), agg.RingBytes);
            foreach (var s in e.GetProperty("stats").EnumerateObject())
            {
                Assert.Equal(s.Value.GetProperty("events").GetInt64(), agg.IngestStatDe(s.Name)!.Value.Events);
            }
        }
        var subs = esperado.GetProperty("suscripciones").EnumerateArray().ToList();
        foreach (var s in subs)
        {
            long? last = s.GetProperty("last_id").ValueKind == JsonValueKind.Null ? null : s.GetProperty("last_id").GetInt64();
            var n = agg.SuscribirFull(last);
            var ctx = $"suscripción last_id={last}";
            Igual(s.GetProperty("filas"), n.Filas, ctx);
            var extra = s.GetProperty("extra");
            Assert.Equal(extra.GetProperty("gap").GetBoolean(), n.Hueco);
            Assert.Equal(extra.GetProperty("resumed").GetBoolean(), n.Reanudada);
            Assert.Equal(extra.GetProperty("hwm").GetInt64(), n.Hwm);
        }
        Igual(esperado.GetProperty("res_hist"), agg.ResHistoria(), "historial de recursos");
        foreach (var kv in esperado.GetProperty("get").EnumerateObject())
        {
            var ev = agg.Get(long.Parse(kv.Name));
            if (kv.Value.ValueKind == JsonValueKind.Null)
            {
                Assert.Null(ev);
            }
            else
            {
                Igual(kv.Value, ev, "get " + kv.Name);
            }
        }
        Igual(esperado.GetProperty("export"), agg.ExportAll(5), "export");
        var clear = esperado.GetProperty("clear");
        var info = agg.Clear();
        Assert.Equal(clear.GetProperty("deleted_events").GetInt64(), Convert.ToInt64(info["deleted_events"]));
        Assert.Equal(0, agg.RingCount);
        Assert.Equal(0, _bd.Store.Count());
        Assert.Equal(0, agg.Total);
        Assert.Equal(0, agg.RingBytes);
        await Task.CompletedTask;
    }

    [Fact]
    public void PendienteLuegoHechoActualizaElAnilloYLaRevision()
    {
        using var agg = Crear(800);
        Evento Con(string estado, object? status, object? dur)
        {
            var e = AlmacenPrueba.Http(1, Ahora - 5, state: estado, status: status, dur: dur, estadoPorDefecto: false);
            e["local_id"] = 1L;
            return e;
        }
        agg.IngestPush("d", [Con("pending", null, null)]);
        agg.IngestPush("d", [Con("done", 500L, 12.0)]);
        var e1 = Assert.Single(agg.RingValores());
        Assert.Equal(2L, e1["rev"]);
        Assert.Equal(500L, e1["status"]);
        agg.IngestPush("d", [Con("done", 500L, 12.0)]); // duplicado: no cambia nada
        Assert.Equal(2L, Assert.Single(agg.RingValores())["rev"]);
    }

    [Fact]
    public void LaReanudacionDevuelveSoloLosPosterioresYElClearFunciona()
    {
        using var agg = Crear(800);
        var lote = Enumerable.Range(1, 20).Select(i =>
        {
            var e = AlmacenPrueba.Http(i, Ahora - 50 + i);
            e["local_id"] = (long)i;
            return (object?)e;
        }).ToList();
        agg.IngestPush("d", lote);
        Assert.Equal(20, agg.RingCount);
        var (filas, hueco, _) = _bd.Store.RowsAfterId(10);
        Assert.Equal(Enumerable.Range(11, 10).Select(i => (long)i), filas.Select(f => (long)f[0]!).Where(i => i > 10));
        Assert.False(hueco);
        Assert.Equal(20L, Convert.ToInt64(agg.Clear()["deleted_events"]));
        Assert.Equal(0, agg.RingCount);
        Assert.Equal(0, _bd.Store.Count());
    }

    [Fact]
    public void UnSuscriptorLentoSeDescartaSinBloquear()
    {
        using var agg = Crear(800);
        agg.SuscribirFull();
        for (var i = 1; i <= 40; i++)
        {
            var e = AlmacenPrueba.Http(i, Ahora - 10);
            e["local_id"] = (long)i;
            agg.IngestPush("d", [e]);
            agg.FlushFull();
        }
        Assert.Equal(0, agg.NumSuscriptores);
    }

    [Fact]
    public void LasSesionesSeObservanAntesDeAlmacenarYElJwtNoLlegaAlAnillo()
    {
        using var agg = Crear(800);
        var e = AlmacenPrueba.Http(1, Ahora - 5);
        e["local_id"] = 1L;
        e["req_headers"] = new List<object?> { new List<object?> { "Authorization", "Bearer cabecera.carga.firma" } };
        agg.IngestPush("d", [e]);
        var ring = JsonPython.Codificar(agg.RingValores());
        Assert.DoesNotContain("cabecera.carga.firma", ring, StringComparison.Ordinal);
        Assert.DoesNotContain("req_headers", ring, StringComparison.Ordinal);
    }

    [Fact]
    public void SinAlmacenElAgregadorAsignaIdsPropios()
    {
        using var agg = new Aggregator(new AggregatorOptions { RingEvents = 3, FullFlushInterval = 3600, PersistIntervalSeconds = 3600 }, null, () => Ahora);
        for (var i = 1; i <= 5; i++)
        {
            var e = AlmacenPrueba.Http(i, Ahora - 5);
            e["local_id"] = (long)i;
            agg.IngestPush("d", [e]);
        }
        Assert.Equal([3L, 4L, 5L], agg.RingValores().Select(x => x.Id!.Value));
        Assert.Equal(5, agg.Total);
    }

    [Fact]
    public void ElHistorialDeRecursosSeLimita()
    {
        using var agg = new Aggregator(new AggregatorOptions { ResourceHistory = 10, ResourceSnapshot = 10, FullFlushInterval = 3600, PersistIntervalSeconds = 3600 },
            _bd.Store, () => Ahora);
        for (var i = 0; i < 25; i++)
        {
            var m = JsonDocument.Parse($$$"""{"t":{{{Ahora - 100 + i}}},"sys":{"cpu":1.0},"svc":{}}""").RootElement.Clone();
            agg.IngestRes("d", [m]);
        }
        Assert.Equal(10, agg.ResHistoria().Count);
    }
}
