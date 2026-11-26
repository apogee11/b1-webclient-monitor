using System.Text.Json;
using B1Monitor.Backend.Core;
using B1Monitor.Backend.Core.Enrollment;
using B1Monitor.Backend.Core.Store;
using B1Monitor.Backend.Tests.Store;

namespace B1Monitor.Backend.Tests.ApiHttp;

/// <summary>Regresiones de la revisión de paridad final (B15): cada prueba reproduce un hallazgo ya corregido.</summary>
public sealed class RevisionFinalTests
{
    [Fact]
    public async Task UnIntervaloDePurgaEnormeNoMataElHiloNiBorraNada()
    {
        using var bd = new AlmacenPrueba();
        bd.Store.PutMany(Enumerable.Range(1, 10).Select(i => (AlmacenPrueba.Http(i, AlmacenPrueba.Ahora - 100 + i), (string?)"d", (long?)i)));
        using var purga = new PurgadorHilo(bd.Store, () => 1e15, () => 3_000_000_000L);
        purga.Solicitar("prueba");
        await Task.Delay(1500);
        Assert.Equal(10, bd.Store.Count());
        Assert.Equal(int.MaxValue, bd.Store.MaxDbMb); // el tope enorme no da la vuelta a negativo
    }

    [Fact]
    public async Task UnMaxDbMbEnormeVíaHttpNoBorraElHistorial()
    {
        using var s = new ServidorPrueba();
        await s.Ingest(Enumerable.Range(1, 10).Select(i => (object)ServidorPrueba.EventoHttp(i, ServidorPrueba.Ahora - 30 + i)));
        Assert.Equal(200, (await s.Enviar("PUT", "/api/settings", new { max_db_mb = 3_000_000_000L, purge_interval_seconds = 1e15 })).Codigo);
        await Task.Delay(2500);
        Assert.Equal(10, s.App.Store.Count());
        Assert.Equal(200, (await s.Get("/api/status")).Codigo);
    }

    [Theory]
    [InlineData("/api/events/window?ts=nan")]
    [InlineData("/api/events/window?from_ts=nan")]
    [InlineData("/api/events?from_ts=nan&to_ts=inf")]
    [InlineData("/api/timeline?from_ts=nan")]
    [InlineData("/api/availability?from=nan&to=1")]
    [InlineData("/api/sessions?at=nan")]
    [InlineData("/api/series?to=nan")]
    [InlineData("/api/series?since=inf")]
    public async Task LosParametrosNoFinitosNuncaDan500(string ruta)
    {
        using var s = new ServidorPrueba();
        var r = await s.Get(ruta);
        Assert.True(r.Codigo is 200 or 400, $"{ruta} -> {r.Codigo} {r.Texto}");
        if (r.Codigo == 200)
        {
            Assert.DoesNotContain("NaN", r.Texto, StringComparison.Ordinal);
            Assert.DoesNotContain("Infinity", r.Texto, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task UnAliasConUtf8InvalidoDa400YUnTtlEnormeDa400()
    {
        using var s = new ServidorPrueba();
        var crudo = System.Text.Encoding.UTF8.GetBytes("{\"detector_aliases\":{\"a\":\"x").Concat(new byte[] { 0xC3, 0x28 })
            .Concat(System.Text.Encoding.UTF8.GetBytes("y\"}}")).ToArray();
        var rq = new HttpRequestMessage(HttpMethod.Put, "/api/settings") { Content = new ByteArrayContent(crudo) };
        rq.Headers.TryAddWithoutValidation("X-Monitor", "1");
        var r = await s.Http.SendAsync(rq);
        Assert.Equal(400, (int)r.StatusCode);
        // /api/enroll/codes con ttl absurdo (loopback + X-Monitor)
        Assert.Equal(400, (await s.Enviar("POST", "/api/enroll/codes", "{\"ttl_seconds\":1e300}")).Codigo);
        Assert.Equal(400, (await s.Enviar("POST", "/api/enroll/codes", new { ttl_seconds = -5 })).Codigo);
    }

    [Fact]
    public async Task UnCuerpoMayorQueElLimiteDeKestrelDa413EnJson()
    {
        using var s = new ServidorPrueba();
        var rq = new HttpRequestMessage(HttpMethod.Put, "/api/settings") { Content = new ByteArrayContent(new byte[9 * 1024 * 1024]) };
        rq.Headers.TryAddWithoutValidation("X-Monitor", "1");
        try
        {
            var r = await s.Http.SendAsync(rq);
            Assert.Equal(413, (int)r.StatusCode);
            Assert.Contains("error", await r.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
        catch (HttpRequestException)
        {
            // el servidor cierra sin esperar a que el cliente termine de subir 9 MB: un reset también es un rechazo válido
        }
        Assert.Equal(200, (await s.Get("/api/status")).Codigo); // y sigue vivo
    }

    [Fact]
    public async Task UnTokenRevocadoNuncaResucitaConRecargasConcurrentes()
    {
        using var s = new ServidorPrueba();
        var altas = s.App.Altas;
        for (var i = 0; i < 60; i++)
        {
            var nombre = "victima" + i;
            var alta = altas.Canjear(altas.CrearCodigo().Codigo, nombre, "1", null);
            s.App.Registro.Recargar();
            Assert.Equal(nombre, s.App.Registro.Resolver(alta.Token));
            var recargas = Enumerable.Range(0, 4).Select(_ => Task.Run(() => s.App.Registro.Recargar())).ToList();
            Assert.True(altas.Revocar(nombre, null));
            recargas.Add(Task.Run(() => s.App.Registro.Recargar()));
            await Task.WhenAll(recargas);
            s.App.Registro.Recargar();
            Assert.Null(s.App.Registro.Resolver(alta.Token));
        }
    }

    [Fact]
    public async Task LaAuditoriaConcurrenteNoFallaYNoCreceSinLimite()
    {
        using var bd = new AlmacenPrueba();
        using var altas = new EnrollmentStore(bd.Ruta);
        await Task.WhenAll(Enumerable.Range(0, 8).Select(h => Task.Run(() =>
        {
            for (var i = 0; i < 1500; i++)
            {
                altas.Auditar("prueba", "d" + h, "10.0.0." + h, null);
            }
        })));
        Assert.True(altas.UltimaAuditoria(20_000).Count <= EnrollmentStore.AuditoriaMaxFilas + 200);
    }

    [Fact]
    public void ConUnTokenRepetidoEnLaTopologiaGanaLaUltimaEntrada()
    {
        var ruta = Path.Combine(Path.GetTempPath(), "b1m_topo_" + Guid.NewGuid().ToString("N")[..8] + ".json");
        File.WriteAllText(ruta, """[{"name":"det1","token":"test-token-0001"},{"name":"det2","token":"test-token-0001"}]""");
        try
        {
            Assert.Equal("det2", new DetectorRegistry(ruta).Resolver("test-token-0001"));
        }
        finally
        {
            File.Delete(ruta);
        }
    }

    [Fact]
    public async Task UnaRutaDeDatosRelativaCuelgaDelFicheroDeConfiguracionNoDelDirectorioActual()
    {
        var carpeta = Path.Combine(Path.GetTempPath(), "b1m_rel_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(carpeta);
        try
        {
            var cfg = Path.Combine(carpeta, "config.json");
            File.WriteAllText(cfg, """{"data_dir":"misdatos","tls":{"enabled":false}}""");
            var o = B1Monitor.Backend.Core.Http.BackendConfig.Cargar(cfg, carpeta, http: true);
            Assert.Equal(Path.Combine(carpeta, "misdatos", "monitor.sqlite"), o.StorePath);
            await Task.CompletedTask;
        }
        finally
        {
            Directory.Delete(carpeta, true);
        }
    }
}
