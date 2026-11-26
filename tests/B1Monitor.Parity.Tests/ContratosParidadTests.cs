using System.Text;
using System.Text.Json;
using B1Monitor.Contracts;
using B1Monitor.Detector.Tests.Support;

namespace B1Monitor.Parity.Tests;

/// <summary>A1: los contratos .NET reproducen sin pérdida lo que el Python serializa (golden de gen_events.py).</summary>
public class ContratosParidadTests
{
    private static string Ruta(string nombre) => Path.Combine(RepoPaths.Golden, "contracts", nombre);

    private static byte[] Bytes(string nombre) => File.ReadAllBytes(Ruta(nombre));

    private static object? Dinamico(ReadOnlySpan<byte> json)
    {
        using var doc = JsonDocument.Parse(json.ToArray());
        return ValorJson.Convertir(doc.RootElement);
    }

    private static void AssertSemantico(ReadOnlySpan<byte> esperado, ReadOnlySpan<byte> actual)
    {
        Assert.True(ValorJson.Iguales(Dinamico(esperado), Dinamico(actual)), "El JSON difiere semánticamente del golden.");
    }

    [Fact]
    public void EventosCompletos_ViajanSinPerderCampos()
    {
        var original = Bytes("events_full.json");
        var eventos = JsonContrato.Leer<List<Evento>>(original);
        Assert.NotNull(eventos);
        Assert.True(eventos!.Count >= 50);
        AssertSemantico(original, JsonContrato.Serializar(eventos));
    }

    [Fact]
    public void NullExplicito_SeConservaYLaClaveAusenteNoSeInventa()
    {
        var eventos = JsonContrato.Leer<List<Evento>>(Bytes("events_full.json"))!;
        var flow = eventos.Single(e => e.Id == 9002);
        Assert.True(flow.ContainsKey("note") && flow["note"] is null);
        Assert.False(flow.ContainsKey("status"));
        var texto = Encoding.UTF8.GetString(JsonContrato.Serializar(flow));
        Assert.Contains("\"note\":null", texto);
        Assert.DoesNotContain("\"status\"", texto);
    }

    [Fact]
    public void PropiedadDesconocida_SeConserva()
    {
        var eventos = JsonContrato.Leer<List<Evento>>(Bytes("events_full.json"))!;
        var ev = eventos.Single(e => e.Id == 9003);
        var viaje = JsonContrato.Leer<Evento>(JsonContrato.Serializar(ev))!;
        Assert.True(ValorJson.Iguales(ev, viaje));
        Assert.True(viaje.ContainsKey("future_field"));
    }

    [Fact]
    public void Utf8_NoSeEscapa()
    {
        var eventos = JsonContrato.Leer<List<Evento>>(Bytes("events_full.json"))!;
        var texto = Encoding.UTF8.GetString(JsonContrato.Serializar(eventos.Single(e => e.Id == 9001)));
        Assert.Contains("ñ", texto);
        Assert.Contains("✓", texto);
        Assert.DoesNotContain("\\u00f1", texto);
    }

    [Fact]
    public void Resumen_CoincideConLocalStoreSummary()
    {
        var completos = JsonContrato.Leer<List<Evento>>(Bytes("events_full.json"))!;
        var resumenes = JsonContrato.Leer<List<Evento>>(Bytes("events_summary.json"))!;
        Assert.Equal(completos.Count, resumenes.Count);
        for (var i = 0; i < completos.Count; i++)
        {
            var obtenido = completos[i].Resumen();
            Assert.True(ValorJson.Iguales(resumenes[i], obtenido), $"Resumen distinto en el evento {completos[i].Id}");
            var ordenSummary = SummaryKeys.Todas.Where(obtenido.ContainsKey).ToList();
            Assert.Equal(ordenSummary, obtenido.Keys.ToList());
        }
    }

    [Fact]
    public void FilaResumen_CoincideConSummaryRow()
    {
        var completos = JsonContrato.Leer<List<Evento>>(Bytes("events_full.json"))!;
        var filas = Dinamico(Bytes("events_rows.json")) as List<object?>;
        Assert.NotNull(filas);
        for (var i = 0; i < completos.Count; i++)
        {
            Assert.True(ValorJson.Iguales(filas![i], completos[i].FilaResumen()), $"Fila distinta en el evento {completos[i].Id}");
        }
    }

    [Fact]
    public void UrlLarga_SeRecortaA159MasPuntosSuspensivos()
    {
        var ev = new Evento { ["url"] = new string('a', 400) };
        var url = (string)ev.Resumen()["url"]!;
        Assert.Equal(160, url.Length);
        Assert.EndsWith("…", url);
    }

    [Fact]
    public void CuerpoDeLote_IdaYVueltaYConAvailYServicios()
    {
        var original = Bytes("ingest_body.json");
        var peticion = JsonContrato.Leer<IngestRequest>(original)!;
        Assert.Equal(51, peticion.Events.Count);
        Assert.Single(peticion.Res);
        Assert.Equal(0.5, peticion.Res[0].SlNodes["50001"].Cpu);
        Assert.False(peticion.Res[0].SlNodes["50002"].Up);
        Assert.NotNull(peticion.Avail);
        Assert.Null(peticion.Avail!.Targets[0].Host);
        Assert.Equal("10.0.0.9", peticion.Avail.Targets[1].Host);
        Assert.False(peticion.Services["tcli"].Probe);
        AssertSemantico(original, JsonContrato.Serializar(peticion));
    }

    [Fact]
    public void LoteVacio_LlevaAvailNullExplicito()
    {
        var latido = new IngestRequest();
        var texto = Encoding.UTF8.GetString(JsonContrato.Serializar(latido));
        Assert.Equal("{\"events\":[],\"res\":[],\"services\":{},\"avail\":null}", texto);
    }

    [Fact]
    public void RespuestaDeIngest_SeLeeConSusTresCampos()
    {
        var r = JsonContrato.Leer<IngestResponse>("{\"ok\":true,\"received\":3,\"res_received\":1}"u8)!;
        Assert.True(r.Ok);
        Assert.Equal(3, r.Received);
        Assert.Equal(1, r.ResReceived);
    }

    [Fact]
    public void MuestraDeRecursosYDisponibilidad_IdaYVuelta()
    {
        var res = Bytes("res_sample.json");
        AssertSemantico(res, JsonContrato.Serializar(JsonContrato.Leer<MuestraRecursos>(res)!));
        var avail = Bytes("avail_snapshot.json");
        AssertSemantico(avail, JsonContrato.Serializar(JsonContrato.Leer<AvailSnapshot>(avail)!));
    }
}
