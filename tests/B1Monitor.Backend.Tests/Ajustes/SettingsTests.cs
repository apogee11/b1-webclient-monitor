using System.Text.Json;
using B1Monitor.Backend.Core;
using B1Monitor.Backend.Tests.Soporte;
using B1Monitor.Contracts;

namespace B1Monitor.Backend.Tests.Ajustes;

/// <summary>B1: <see cref="Settings"/> reproduce a <c>settings.py</c> (golden de gen_settings.py) y los casos de test_store.py.</summary>
public class SettingsTests : IDisposable
{
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "b1mon_set_" + Guid.NewGuid().ToString("N")[..8]);

    public SettingsTests() => Directory.CreateDirectory(_tmp);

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

    private string Ruta => Path.Combine(_tmp, "rs.json");

    private static JsonElement Json(string texto) => JsonDocument.Parse(texto).RootElement;

    public static IEnumerable<object[]> Casos()
    {
        var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(RutasRepo.Golden, "settings", "casos.json")));
        return doc.RootElement.EnumerateArray().Select(c => new object[] { c.GetProperty("nombre").GetString()! });
    }

    private static JsonElement Caso(string nombre) =>
        JsonDocument.Parse(File.ReadAllBytes(Path.Combine(RutasRepo.Golden, "settings", "casos.json")))
            .RootElement.EnumerateArray().First(c => c.GetProperty("nombre").GetString() == nombre);

    private static void IgualesNumericos(JsonElement esperado, JsonElement actual, string ctx)
    {
        Assert.Equal(esperado.EnumerateObject().Select(p => p.Name), actual.EnumerateObject().Select(p => p.Name));
        Assert.True(ValorJson.Iguales(ValorJson.Convertir(esperado), ValorJson.Convertir(actual)),
            $"{ctx}: esperado {esperado.GetRawText()} pero fue {actual.GetRawText()}");
    }

    [Theory]
    [MemberData(nameof(Casos))]
    public void ReproduceAlPython(string nombre)
    {
        var caso = Caso(nombre);
        if (caso.GetProperty("fichero").ValueKind != JsonValueKind.Null)
        {
            File.WriteAllText(Ruta, caso.GetProperty("fichero").GetRawText());
        }
        var s = new Settings(Ruta);
        IgualesNumericos(caso.GetProperty("inicial"), Json(System.Text.Encoding.UTF8.GetString(s.ComoJson())), nombre + " inicial");
        var migrado = caso.GetProperty("migrated");
        Assert.Equal(migrado.ValueKind == JsonValueKind.Null ? null : migrado.GetString(), s.Migrado);
        var ops = caso.GetProperty("ops").EnumerateArray().ToList();
        var res = caso.GetProperty("resultados").EnumerateArray().ToList();
        for (var i = 0; i < ops.Count; i++)
        {
            var ctx = $"{nombre} op#{i}";
            if (res[i].TryGetProperty("error", out var err))
            {
                var ex = Assert.Throws<AjusteInvalidoException>(() => s.Actualizar(ops[i].GetProperty("update")));
                Assert.Equal(err.GetString(), ex.Message);
            }
            else
            {
                var obtenido = Json(System.Text.Encoding.UTF8.GetString(s.Actualizar(ops[i].GetProperty("update"))));
                IgualesNumericos(res[i].GetProperty("ok"), obtenido, ctx);
            }
        }
        IgualesNumericos(caso.GetProperty("final"), Json(System.Text.Encoding.UTF8.GetString(s.ComoJson())), nombre + " final");
        var persistido = caso.GetProperty("persistido");
        if (persistido.ValueKind == JsonValueKind.Null)
        {
            Assert.False(File.Exists(Ruta));
        }
        else
        {
            IgualesNumericos(persistido, Json(File.ReadAllText(Ruta)), nombre + " persistido");
        }
    }

    [Fact]
    public void LeeLosValoresTipados()
    {
        File.WriteAllText(Ruta, """{"retention_seconds":3600,"purge_interval_seconds":9,"max_db_mb":5,"detector_aliases":{"a":"A"}}""");
        var s = new Settings(Ruta);
        Assert.Equal(3600, s.RetentionSeconds);
        Assert.Equal(9, s.PurgeIntervalSeconds);
        Assert.Equal(5, s.MaxDbMb);
        Assert.Equal("A", s.DetectorAliases["a"]);
    }

    [Fact]
    public void PushInterval_DefectoValidacionYPersistencia()
    {
        var s = new Settings(Ruta);
        Assert.Equal(1.5, s.PushIntervalSeconds);
        s.Actualizar(Json("""{"push_interval_seconds":500}"""));
        Assert.Equal(500, new Settings(Ruta).PushIntervalSeconds);
        foreach (var malo in new[] { "0.5", "3601", "\"x\"" })
        {
            Assert.Throws<AjusteInvalidoException>(() => s.Actualizar(Json("{\"push_interval_seconds\":" + malo + "}")));
        }
        Assert.Equal(500, s.PushIntervalSeconds);
    }

    [Fact]
    public void CentralServerName_SePersisteYVacioVuelveAlDefecto()
    {
        var s = new Settings(Ruta);
        s.Actualizar(Json("""{"central_server_name":"  Monitor UAT  "}"""));
        Assert.Equal("Monitor UAT", new Settings(Ruta).ComoDiccionario()["central_server_name"]);
        Assert.Throws<AjusteInvalidoException>(() => s.Actualizar(Json("""{"central_server_name":5}""")));
        s.Actualizar(Json("""{"central_server_name":""}"""));
        Assert.False(new Settings(Ruta).ComoDiccionario().ContainsKey("central_server_name"));
    }

    [Fact]
    public void FicheroCorruptoDejaLosDefectos()
    {
        File.WriteAllText(Ruta, "{no es json");
        var s = new Settings(Ruta);
        Assert.Equal(Settings.RetencionDefecto, s.RetentionSeconds);
        Assert.Null(s.Migrado);
    }

    [Fact]
    public void LaActualizacionPersisteYSeRecarga()
    {
        var s = new Settings(Ruta);
        s.Actualizar(Json("""{"retention_seconds":7200}"""));
        Assert.Equal(7200, new Settings(Ruta).RetentionSeconds);
    }
}
