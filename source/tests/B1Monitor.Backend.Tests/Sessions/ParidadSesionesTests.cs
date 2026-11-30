using System.Text.Json;
using System.Text.Json.Nodes;
using B1Monitor.Backend.Core.Sessions;
using B1Monitor.Backend.Tests.Soporte;
using B1Monitor.Backend.Tests.Store;
using B1Monitor.Contracts;

namespace B1Monitor.Backend.Tests.Sessions;

/// <summary>B6: paridad con <c>sessions.py</c> + <c>eventstore.py</c> (golden de <c>gen_backend_sessions.py</c>).</summary>
public class ParidadSesionesTests
{
    private static readonly string Dir = Path.Combine(RutasRepo.Golden, "backend_sessions");

    private static JsonElement Leer(string n) => JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Dir, n))).RootElement;

    /// <summary>Igualdad JSON con tolerancia numérica Y mismo orden de claves.</summary>
    private static void Igual(JsonElement e, JsonElement a, string ruta)
    {
        if (e.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            Assert.True(e.ValueKind == a.ValueKind, $"{ruta}: {e.ValueKind} frente a {a.ValueKind}");
            return;
        }
        Assert.True(e.ValueKind == a.ValueKind, $"{ruta}: tipo {e.ValueKind} frente a {a.ValueKind}");
        switch (e.ValueKind)
        {
            case JsonValueKind.Number:
                Assert.True(Math.Abs(e.GetDouble() - a.GetDouble()) <= 1e-9, $"{ruta}: {e.GetDouble()} frente a {a.GetDouble()}");
                break;
            case JsonValueKind.String:
                Assert.True(e.GetString() == a.GetString(), $"{ruta}: '{e.GetString()}' frente a '{a.GetString()}'");
                break;
            case JsonValueKind.Array:
                Assert.True(e.GetArrayLength() == a.GetArrayLength(), $"{ruta}: longitud {e.GetArrayLength()} frente a {a.GetArrayLength()}");
                var i = 0;
                foreach (var (x, y) in e.EnumerateArray().Zip(a.EnumerateArray()))
                {
                    Igual(x, y, $"{ruta}[{i++}]");
                }
                break;
            case JsonValueKind.Object:
                var ke = e.EnumerateObject().Select(p => p.Name).ToList();
                var ka = a.EnumerateObject().Select(p => p.Name).ToList();
                Assert.True(ke.SequenceEqual(ka), $"{ruta}: claves {string.Join(",", ke)} frente a {string.Join(",", ka)}");
                foreach (var p in e.EnumerateObject())
                {
                    Igual(p.Value, a.GetProperty(p.Name), $"{ruta}.{p.Name}");
                }
                break;
        }
    }

    private static JsonElement Js(object? o) => JsonSerializer.SerializeToElement(o);

    private static object Toques(IEnumerable<(string Skey, long Minute, long N)> t) =>
        t.Select(x => new object[] { x.Skey, x.Minute, x.N }).ToList();

    [Fact]
    public void LaMismaSecuenciaDaLosMismosResultadosYTablas()
    {
        var seq = Leer("secuencia.json");
        var res = Leer("resultados.json").GetProperty("results").EnumerateArray().ToList();
        var tablas = Leer("tablas.json");
        var reloj = seq.GetProperty("clock").GetDouble();
        var pasos = seq.GetProperty("steps").EnumerateArray().ToList();
        Assert.Equal(res.Count, pasos.Count);
        using var bd = new AlmacenPrueba(reloj);
        var max = seq.GetProperty("max_sessions").GetInt32();
        var tr = new SessionTracker(() => reloj, max);
        for (var i = 0; i < pasos.Count; i++)
        {
            var st = pasos[i];
            var ruta = $"paso{i}({st.GetProperty("op").GetString()})";
            switch (st.GetProperty("op").GetString())
            {
                case "obs":
                    var ev = JsonSerializer.Deserialize<Evento>(st.GetProperty("ev").GetRawText())!;
                    tr.Observe(ev);
                    Igual(res[i], Js(new Dictionary<string, object?> { ["sess"] = ev.TryGetValue("sess", out var s) ? s : null }), ruta);
                    break;
                case "snap":
                    var n = st.GetProperty("now");
                    Igual(res[i], Js(tr.Snapshot(n.ValueKind == JsonValueKind.Null ? null : n.GetDouble())), ruta);
                    break;
                case "drain" or "flush":
                    var d = tr.Drain();
                    if (st.GetProperty("op").GetString() == "flush")
                    {
                        bd.Store.SessionsWrite(d);
                    }
                    Igual(res[i], Js(new Dictionary<string, object?> { ["rows"] = d.Rows, ["touches"] = Toques(d.Touches) }), ruta);
                    break;
                case "at":
                    var t = st.GetProperty("t").GetDouble();
                    var w = st.GetProperty("window");
                    var rows = w.ValueKind == JsonValueKind.Null ? bd.Store.SessionsAt(t) : bd.Store.SessionsAt(t, w.GetDouble());
                    var vistas = SessionTracker.ViewsFromRows(rows, t);
                    Igual(res[i], Js(new Dictionary<string, object?> { ["rows"] = rows, ["views"] = vistas }), ruta);
                    break;
                case "restart":
                    var cargadas = bd.Store.SessionsLoadRecent(st.GetProperty("since").GetDouble());
                    tr = new SessionTracker(() => reloj, max);
                    tr.Restore(cargadas);
                    Igual(res[i], Js(new Dictionary<string, object?>
                    {
                        ["rows"] = cargadas.OrderBy(r => (string)r["skey"]!, StringComparer.Ordinal).ToList(),
                    }), ruta);
                    break;
                case "clock":
                    reloj = st.GetProperty("value").GetDouble();
                    break;
                case "clear":
                    tr.Clear();
                    break;
                default:
                    Assert.Fail("op desconocida");
                    break;
            }
        }
        Assert.Contains(res, r => r.ValueKind == JsonValueKind.Object && r.TryGetProperty("sess", out var s) && s.ValueKind == JsonValueKind.String);
        bd.Store.Dispose();
        Igual(tablas.GetProperty("sessions"), Js(Volcar(bd.Consulta("SELECT * FROM sessions ORDER BY skey"))), "sessions");
        Igual(tablas.GetProperty("session_touch"), Js(Volcar(bd.Consulta("SELECT skey,minute,n FROM session_touch ORDER BY skey,minute"))), "session_touch");
    }

    private static JsonArray Volcar(List<object?[]> filas)
    {
        var a = new JsonArray();
        foreach (var f in filas)
        {
            a.Add(new JsonArray(f.Select(v => v switch
            {
                null => (JsonNode?)null,
                long l => JsonValue.Create(l),
                double d => JsonValue.Create(d),
                _ => JsonValue.Create((string)v),
            }).ToArray()));
        }
        return a;
    }
}
