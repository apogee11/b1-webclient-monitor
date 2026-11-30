using System.Text.Json;
using B1Monitor.Contracts;
using B1Monitor.Detector.Core.Availability;
using B1Monitor.Detector.Core.Push;
using B1Monitor.Detector.Core.Store;
using B1Monitor.Detector.Tests.Support;

namespace B1Monitor.Detector.Tests;

/// <summary>A8: para el mismo estado de la cola, el cuerpo del lote .NET equivale al que envía el pusher Python.</summary>
public class PusherParidadTests
{
    public static IEnumerable<object[]> Casos() =>
        Directory.GetFiles(Path.Combine(RepoPaths.Golden, "pusher"), "*.json").OrderBy(f => f)
            .Select(f => new object[] { Path.GetFileName(f) });

    private sealed class Fuente(AvailSnapshot? s) : IAvailSource
    {
        public AvailSnapshot? Snapshot() => s;
    }

    [Theory]
    [MemberData(nameof(Casos))]
    public async Task CuerpoDelLote_EsEquivalenteAlDelPython(string caso)
    {
        var g = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(RepoPaths.Golden, "pusher", caso))).RootElement;
        var tmp = Path.Combine(Path.GetTempPath(), "b1mon_pp_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmp);
        try
        {
            using var almacen = new EventStore(Path.Combine(tmp, "d.sqlite"));
            var local = new LocalStore(800, 5_000_000, null, almacen);
            foreach (var e in g.GetProperty("events").EnumerateArray())
            {
                almacen.Put(JsonContrato.Leer<Evento>(System.Text.Encoding.UTF8.GetBytes(e.GetRawText()))!);
            }
            almacen.SetLastPushedId(g.GetProperty("last_pushed").GetInt64());
            foreach (var m in g.GetProperty("res").EnumerateArray())
            {
                local.Broadcast("res", JsonContrato.Leer<MuestraRecursos>(System.Text.Encoding.UTF8.GetBytes(m.GetRawText())));
            }
            var avail = g.GetProperty("avail").ValueKind == JsonValueKind.Null
                ? null
                : JsonContrato.Leer<AvailSnapshot>(System.Text.Encoding.UTF8.GetBytes(g.GetProperty("avail").GetRawText()));
            var servicios = JsonContrato.Leer<Dictionary<string, ServicioCatalogo>>(
                System.Text.Encoding.UTF8.GetBytes(g.GetProperty("services").GetRawText()))!;

            await using var rx = new ReceptorIngest();
            using var pusher = new Pusher("det-test", almacen, "test-token-0001", servicios,
                new PushOptions { BackendUrl = rx.Url, AllowInsecureHttp = true, BatchMaxEvents = g.GetProperty("batch_max").GetInt32() },
                "1.0.0", local, avail is null ? null : new Fuente(avail));
            Assert.True(await pusher.EmpujarUnaVezAsync());

            var esperado = ValorJson.Convertir(g.GetProperty("body"));
            var recibido = ValorJson.Convertir(JsonDocument.Parse(rx.Ultima.Cuerpo).RootElement);
            Assert.True(ValorJson.Iguales(esperado, recibido),
                $"{caso}: el lote difiere.\nPython: {JsonSerializer.Serialize(esperado)}\n.NET: {JsonSerializer.Serialize(recibido)}");
        }
        finally
        {
            Directory.Delete(tmp, true);
        }
    }
}
