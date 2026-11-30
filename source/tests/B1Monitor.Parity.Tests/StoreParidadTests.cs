using System.Text.Json;
using B1Monitor.Contracts;
using B1Monitor.Detector.Core.Store;
using B1Monitor.Detector.Tests.Support;

namespace B1Monitor.Parity.Tests;

/// <summary>A7: el EventStore y el LocalStore .NET devuelven, operación a operación, lo mismo que los Python (golden de gen_store.py).</summary>
public class StoreParidadTests : IDisposable
{
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "b1mon_store_" + Guid.NewGuid().ToString("N")[..8]);

    public StoreParidadTests() => Directory.CreateDirectory(_tmp);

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

    private static string Dir => Path.Combine(RepoPaths.Golden, "store");

    public static IEnumerable<object[]> Escenarios(string prefijo) =>
        Directory.GetFiles(Dir, prefijo + "*.json").OrderBy(f => f).Select(f => new object[] { Path.GetFileName(f) });

    public static IEnumerable<object[]> EventStores() => Escenarios("es_");

    public static IEnumerable<object[]> LocalStores() => Escenarios("ls_");

    private static JsonElement Leer(string nombre) => JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Dir, nombre))).RootElement;

    private static Evento ComoEvento(JsonElement e) => (Evento)JsonContrato.Leer<Evento>(System.Text.Encoding.UTF8.GetBytes(e.GetRawText()))!;

    private static object? Dinamico(JsonElement e) => ValorJson.Convertir(e);

    private static void Igual(object? esperado, object? actual, string contexto) =>
        Assert.True(ValorJson.Iguales(esperado, actual),
            $"{contexto}: esperado {JsonSerializer.Serialize(esperado)} pero fue {JsonSerializer.Serialize(actual)}");

    [Theory]
    [MemberData(nameof(EventStores))]
    public void EventStore_ReproduceAlPython(string nombre)
    {
        var g = Leer(nombre);
        using var es = new EventStore(Path.Combine(_tmp, "e.sqlite"), g.GetProperty("max_events").GetInt32());
        var ops = g.GetProperty("ops").EnumerateArray().ToList();
        var res = g.GetProperty("results").EnumerateArray().ToList();
        for (var i = 0; i < ops.Count; i++)
        {
            var op = ops[i];
            var k = op.GetProperty("op").GetString();
            var ctx = $"{nombre} op#{i} {k}";
            object? obtenido = null;
            switch (k)
            {
                case "put":
                    es.Put(ComoEvento(op.GetProperty("ev")));
                    break;
                case "put_many":
                    foreach (var e in op.GetProperty("evs").EnumerateArray())
                    {
                        es.Put(ComoEvento(e));
                    }
                    break;
                case "set_last":
                    es.SetLastPushedId(op.GetProperty("id").GetInt64());
                    break;
                case "get_last":
                    obtenido = es.GetLastPushedId();
                    break;
                case "stats":
                    var s = es.GetPurgeStats();
                    obtenido = new Dictionary<string, object?> { ["last_pushed_id"] = s.LastPushedId, ["purged_unacked_total"] = s.PurgedUnackedTotal };
                    break;
                case "pending":
                    obtenido = es.PendingSince(op.GetProperty("last").GetInt64(),
                        op.TryGetProperty("limit", out var lim) ? lim.GetInt32() : 500).Cast<object?>().ToList();
                    break;
                case "get_many":
                    obtenido = es.GetMany(op.GetProperty("ids").EnumerateArray().Select(x => x.GetInt64()))
                        .ToDictionary(kv => kv.Key.ToString(System.Globalization.CultureInfo.InvariantCulture), kv => (object?)kv.Value);
                    break;
                case "recent_pending":
                    obtenido = es.RecentPendingHttp(op.GetProperty("since").GetDouble(), op.GetProperty("upto").GetInt64())
                        .Cast<object?>().ToList();
                    break;
                case "get":
                    obtenido = es.Get(op.GetProperty("id").GetInt64());
                    break;
                case "count":
                    obtenido = es.Count();
                    break;
                case "max_id":
                    obtenido = es.MaxId();
                    break;
                case "export":
                    obtenido = es.ExportRecent(op.GetProperty("limit").GetInt32()).Cast<object?>().ToList();
                    break;
                case "clear":
                    es.Clear();
                    break;
                default:
                    throw new InvalidOperationException("operación desconocida " + k);
            }
            Igual(Dinamico(res[i]), obtenido, ctx);
        }
    }

    [Theory]
    [MemberData(nameof(LocalStores))]
    public void LocalStore_ReproduceAlPython(string nombre)
    {
        var g = Leer(nombre);
        var p = g.GetProperty("params");
        EventStore? almacen = g.GetProperty("with_store").GetBoolean() ? new EventStore(Path.Combine(_tmp, "l.sqlite")) : null;
        using var _ = almacen;
        var ls = new LocalStore(p.GetProperty("max_events").GetInt32(), p.GetProperty("budget").GetInt64(), null, almacen,
            p.TryGetProperty("res_history", out var rh) ? rh.GetInt32() : 200,
            p.TryGetProperty("start_id", out var si) ? si.GetInt64() : 1);
        var ops = g.GetProperty("ops").EnumerateArray().ToList();
        var res = g.GetProperty("results").EnumerateArray().ToList();
        for (var i = 0; i < ops.Count; i++)
        {
            var op = ops[i];
            var k = op.GetProperty("op").GetString();
            var ctx = $"{nombre} op#{i} {k}";
            object? obtenido = null;
            switch (k)
            {
                case "new_id":
                    obtenido = ls.NewId();
                    break;
                case "publish":
                    var ev = ComoEvento(op.GetProperty("ev"));
                    ls.Publish(ev);
                    obtenido = new Dictionary<string, object?> { ["rev"] = ev["rev"] };
                    break;
                case "res":
                    ls.Broadcast("res", Dinamico(op.GetProperty("payload")));
                    break;
                case "events_since":
                    var (c, filas) = ls.EventsSince(op.GetProperty("cursor").GetInt64(),
                        op.TryGetProperty("limit", out var l1) ? l1.GetInt32() : 500);
                    obtenido = new Dictionary<string, object?> { ["cursor"] = c, ["rows"] = filas };
                    break;
                case "resources_since":
                    var (c2, items) = ls.ResourcesSince(op.GetProperty("cursor").GetInt64(),
                        op.TryGetProperty("limit", out var l2) ? l2.GetInt32() : 200);
                    obtenido = new Dictionary<string, object?> { ["cursor"] = c2, ["items"] = items };
                    break;
                case "get":
                    obtenido = ls.Get(op.GetProperty("id").GetInt64());
                    break;
                case "export":
                    obtenido = ls.ExportAll(op.GetProperty("limit").GetInt32()).Cast<object?>().ToList();
                    break;
                case "counters":
                    obtenido = new Dictionary<string, object?> { ["total"] = ls.Total, ["bytes"] = ls.Bytes, ["ring"] = ls.EnAnillo };
                    break;
                case "clear":
                    ls.Clear();
                    break;
                default:
                    throw new InvalidOperationException("operación desconocida " + k);
            }
            Igual(Dinamico(res[i]), obtenido, ctx);
        }
    }

    [Fact]
    public void BdCreadaPorElDetectorPython_SeAbreYSeLee()
    {
        var copia = Path.Combine(_tmp, "py.sqlite");
        File.Copy(Path.Combine(Dir, "py_created.sqlite"), copia);
        var esperado = Leer("py_created.json");
        using var es = new EventStore(copia);
        Assert.Equal(esperado.GetProperty("count").GetInt32(), es.Count());
        Assert.Equal(esperado.GetProperty("max_id").GetInt64(), es.MaxId());
        var st = es.GetPurgeStats();
        Assert.Equal(esperado.GetProperty("stats").GetProperty("last_pushed_id").GetInt64(), st.LastPushedId);
        Assert.Equal(esperado.GetProperty("stats").GetProperty("purged_unacked_total").GetInt64(), st.PurgedUnackedTotal);
        Assert.Equal(esperado.GetProperty("pending_ids").EnumerateArray().Select(x => x.GetInt64()),
            es.PendingSince(10).Select(e => e.Id!.Value));
        Assert.Equal(esperado.GetProperty("recent_pending").EnumerateArray().Select(x => x.GetInt64()), es.RecentPendingHttp(0, 30));
        Igual(Dinamico(esperado.GetProperty("ev5")), es.Get(5), "ev5");
        es.Put(new Evento { ["id"] = 31L, ["kind"] = "http", ["state"] = "done", ["ts"] = 1.0 });
        Assert.Equal(31, es.MaxId());
    }

    [Fact]
    public void EventStore_TrasReabrir_ConservaIdsYCursor()
    {
        var ruta = Path.Combine(_tmp, "r.sqlite");
        using (var a = new EventStore(ruta))
        {
            a.Put(new Evento { ["id"] = 5L, ["kind"] = "http", ["ts"] = 1.0 });
            a.SetLastPushedId(5);
        }
        using var b = new EventStore(ruta);
        Assert.Equal(5, b.MaxId());
        Assert.Equal(5, b.GetLastPushedId());
        Assert.Empty(b.PendingSince(5));
    }

    [Fact]
    public void LocalStore_GuardaJsonlDiarioSoloConEstadosFinales()
    {
        var carpeta = Path.Combine(_tmp, "save");
        var ls = new LocalStore(100, 5_000_000, carpeta);
        ls.Publish(new Evento { ["id"] = 1L, ["kind"] = "http", ["state"] = "pending" });
        ls.Publish(new Evento { ["id"] = 1L, ["kind"] = "http", ["state"] = "done", ["_interno"] = 1L });
        ls.Cerrar();
        var ficheros = Directory.GetFiles(carpeta, "*.jsonl");
        Assert.Single(ficheros);
        var lineas = File.ReadAllLines(ficheros[0]);
        Assert.Single(lineas);
        Assert.DoesNotContain("_interno", lineas[0]);
    }
}
