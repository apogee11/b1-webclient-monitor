using System.Text.Json;
using System.Text.Json.Nodes;
using B1Monitor.Backend.Core.Store;
using B1Monitor.Contracts;
using Microsoft.Data.Sqlite;

namespace B1Monitor.Backend.Tests.Store;

/// <summary>Carpeta temporal con una BD de prueba (nunca <c>data/monitor.sqlite</c>); se borra al terminar.</summary>
public sealed class AlmacenPrueba : IDisposable
{
    public const double Ahora = 1_800_000_000.0;

    private readonly string _carpeta = Path.Combine(Path.GetTempPath(), "b1m_store_" + Guid.NewGuid().ToString("N"));

    public AlmacenPrueba(double ahora = Ahora, double retencion = 7 * 86400)
    {
        Directory.CreateDirectory(_carpeta);
        Ruta = Path.Combine(_carpeta, "t.sqlite");
        Reloj = ahora;
        Store = new EventStore(Ruta, retencion, maxDbMb: 0, reloj: () => Reloj);
    }

    public string Carpeta => _carpeta;

    public string Ruta { get; }

    public double Reloj { get; set; }

    public EventStore Store { get; private set; }

    /// <summary>Cierra y vuelve a abrir el almacén sobre el mismo fichero.</summary>
    public void Reabrir()
    {
        Store.Dispose();
        Store = new EventStore(Ruta, 7 * 86400, maxDbMb: 0, reloj: () => Reloj);
    }

    public static Evento Http(long localId, double ts, string service = "tcli", object? status = null, object? dur = null,
        string state = "done", string kind = "http", bool estadoPorDefecto = true)
    {
        if (estadoPorDefecto)
        {
            status ??= 200L;
            dur ??= 40.0;
        }
        var hecho = state == "done";
        return new Evento
        {
            ["kind"] = kind, ["ts"] = ts, ["te"] = hecho ? ts + 40.0 / 1000.0 : null, ["state"] = state,
            ["service"] = service, ["port"] = 9902L, ["src"] = "127.0.0.1:50000", ["src_proc"] = "gate",
            ["src_remote"] = false, ["dst"] = "127.0.0.1:9902", ["proto"] = "HTTP/1.1", ["method"] = "GET",
            ["url"] = "/tcli/x/" + (localId % 50), ["status"] = hecho ? status : null, ["dur"] = hecho ? dur : null,
            ["trace"] = localId.ToString("x32"),
        };
    }

    /// <summary>Consulta de lectura con una conexión propia (independiente del almacén).</summary>
    public List<object?[]> Consulta(string sql, params object?[] args)
    {
        using var c = EventStore.Abrir(Ruta, SqliteOpenMode.ReadOnly);
        return EventStore.Filas(c, sql, args);
    }

    public long Escalar(string sql, params object?[] args) => Convert.ToInt64(Consulta(sql, args)[0][0] ?? 0L);

    /// <summary>Contenido completo de las tablas de eventos y agregados con la forma del <c>tablas.json</c> golden.</summary>
    public static JsonObject VolcarTablas(string ruta)
    {
        using var c = EventStore.Abrir(ruta, SqliteOpenMode.ReadOnly);
        var salida = new JsonObject();
        var cols = EventStore.Filas(c, "PRAGMA table_info(events)").Select(r => (string)r[1]!).ToList();
        var eventos = new JsonArray();
        foreach (var f in EventStore.Filas(c, "SELECT * FROM events ORDER BY id"))
        {
            var o = new JsonObject();
            for (var i = 0; i < cols.Count; i++)
            {
                o[cols[i]] = cols[i] == "data" ? JsonNode.Parse((string)f[i]!) : ANodo(f[i]);
            }
            o["data_raw"] = (string)f[cols.IndexOf("data")]!;
            eventos.Add(o);
        }
        salida["events"] = eventos;
        foreach (var tier in AlmacenConstantes.Tiers)
        {
            salida[$"agg_n{tier}"] = Filas(c,
                $"SELECT b,service,kind,ext,cls,n,sum_dur,max_dur FROM agg_n{tier} ORDER BY b,service,kind,ext,cls");
            salida[$"agg_h{tier}"] = Filas(c, $"SELECT b,service,cls,bin,n FROM agg_h{tier} ORDER BY b,service,cls,bin");
        }
        var meta = new JsonObject();
        foreach (var f in EventStore.Filas(c, "SELECT k,v FROM meta"))
        {
            meta[(string)f[0]!] = (string?)f[1];
        }
        salida["meta"] = meta;
        return salida;
    }

    private static JsonArray Filas(SqliteConnection c, string sql)
    {
        var a = new JsonArray();
        foreach (var f in EventStore.Filas(c, sql))
        {
            var fila = new JsonArray();
            foreach (var v in f)
            {
                fila.Add(ANodo(v));
            }
            a.Add(fila);
        }
        return a;
    }

    private static JsonNode? ANodo(object? v) => v switch
    {
        null => null,
        long l => JsonValue.Create(l),
        double d => JsonValue.Create(d),
        string s => JsonValue.Create(s),
        _ => throw new NotSupportedException(v.GetType().Name),
    };

    /// <summary>Igualdad JSON semántica: números con tolerancia, objetos sin importar el orden de claves.</summary>
    public static void AssertJsonIgual(JsonElement esperado, JsonElement actual, string ruta = "$", double tol = 1e-9)
    {
        Assert.True(esperado.ValueKind == actual.ValueKind
                    || (EsBool(esperado) && EsBool(actual)), $"{ruta}: tipo {esperado.ValueKind} frente a {actual.ValueKind}");
        switch (esperado.ValueKind)
        {
            case JsonValueKind.Number:
                var a = esperado.GetDouble();
                var b = actual.GetDouble();
                Assert.True(Math.Abs(a - b) <= Math.Max(tol, Math.Abs(a) * 1e-12), $"{ruta}: {a} frente a {b}");
                break;
            case JsonValueKind.String:
                Assert.Equal(esperado.GetString(), actual.GetString());
                break;
            case JsonValueKind.Array:
                Assert.True(esperado.GetArrayLength() == actual.GetArrayLength(),
                    $"{ruta}: longitud {esperado.GetArrayLength()} frente a {actual.GetArrayLength()}");
                var i = 0;
                foreach (var (x, y) in esperado.EnumerateArray().Zip(actual.EnumerateArray()))
                {
                    AssertJsonIgual(x, y, $"{ruta}[{i++}]", tol);
                }
                break;
            case JsonValueKind.Object:
                var ke = esperado.EnumerateObject().Select(p => p.Name).Order().ToList();
                var ka = actual.EnumerateObject().Select(p => p.Name).Order().ToList();
                Assert.True(ke.SequenceEqual(ka), $"{ruta}: claves {string.Join(",", ke)} frente a {string.Join(",", ka)}");
                foreach (var p in esperado.EnumerateObject())
                {
                    AssertJsonIgual(p.Value, actual.GetProperty(p.Name), $"{ruta}.{p.Name}", tol);
                }
                break;
            case JsonValueKind.True or JsonValueKind.False:
                Assert.Equal(esperado.ValueKind, actual.ValueKind);
                break;
        }
    }

    private static bool EsBool(JsonElement e) => e.ValueKind is JsonValueKind.True or JsonValueKind.False;

    public void Dispose()
    {
        Store.Dispose();
        try
        {
            Directory.Delete(_carpeta, true);
        }
        catch (IOException)
        {
            // un antivirus o el indexador puede retener el fichero un instante; es una carpeta temporal
        }
    }
}
