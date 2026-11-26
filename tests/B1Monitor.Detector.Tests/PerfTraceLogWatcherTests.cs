using System.Text.Json;
using B1Monitor.Contracts;
using B1Monitor.Detector.Core.Capture;
using B1Monitor.Detector.Core.Config;
using B1Monitor.Detector.Core.Logs;
using B1Monitor.Detector.Tests.Support;

namespace B1Monitor.Detector.Tests;

/// <summary>
/// Seguidor de los <c>perf-trace</c> del Web Client (modo logs, ADR 0004). Las muestras de <c>golden/perf_trace</c> son trozos
/// REALES de un Web Client con los valores enmascarados (trazas renumeradas, literales a 'X', Args vaciados, host y base
/// renombrados); <c>sintetico.log</c> es inventado y lleva valores «secretos» para comprobar que no salen.
/// </summary>
public sealed class PerfTraceLogWatcherTests : IDisposable
{
    private sealed class Destino : IEventSink
    {
        private long _n;

        public List<Evento> Publicados { get; } = new();

        public long NewId() => ++_n;

        public void Publish(Evento evento) => Publicados.Add(evento.Clonar());

        public void Broadcast(string tipo, object? carga)
        {
        }
    }

    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "b1mon_pt_" + Guid.NewGuid().ToString("N")[..8]);

    public PerfTraceLogWatcherTests() => Directory.CreateDirectory(_tmp);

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

    private static string Muestra(string nombre) => Path.Combine(RepoPaths.Golden, "perf_trace", nombre);

    private static Destino Procesar(string fichero, bool sniffer = false, PerfTraceOptions? opc = null)
    {
        var d = new Destino();
        var w = new PerfTraceLogWatcher(d, ".", opc, null, sniffer, () => 0, TimeZoneInfo.Utc);
        w.ProcesarLinea(File.ReadAllText(Muestra(fichero)));     // el bloque entero: las sentencias multilínea se unen
        w.Vaciar();
        return d;
    }

    [Fact]
    public void Tcli_SinSniffer_AtribuyeServiceLayerExtnYCrystal()
    {
        var evs = Procesar("Tcli-muestra.log").Publicados;
        Assert.Equal(6, evs.Count);
        Assert.All(evs, e =>
        {
            Assert.Equal("http", e.Kind);
            Assert.Equal("perf-trace (log)", e.Texto("proto"));
            Assert.Equal("perf-trace-log", e.Texto("source"));
            Assert.Equal(32, e.Texto("trace")!.Length);
            Assert.False(e.Booleano("src_remote"));
        });

        var sl = Assert.Single(evs, e => e.Service == "servicelayer");
        Assert.Equal("tcli", sl.Texto("src_proc"));                // origen cierto: lo escribe Tcli
        Assert.Equal("GET", sl.Method);
        Assert.Equal("/Environment/flags", sl.Url);
        Assert.Equal(106d, sl.Real("dur"));
        Assert.Equal("servicelayer:50000", sl.Texto("dst"));
        Assert.Equal("EnvironmentFeign.getFlags()", sl.Texto("fn"));
        Assert.Equal("0000000000000000a1b2c3d4e5f60002", sl.Texto("trace"));
        Assert.Equal(sl.Real("ts")!.Value + 0.106, sl.Real("te")!.Value, 3);

        Assert.DoesNotContain(evs, e => e.Service == "sql" || e.Method == "SQL");
    }

    [Fact]
    public void BaseDeDatos_NoSePublicaNada_AunqueElLogLaRegistre()
    {
        // las muestras SÍ llevan saltos «--> DB» (sentencias y funciones DAO): el monitor no da soporte a SQL
        foreach (var muestra in new[] { "Tcli-muestra.log", "Auth-muestra.log", "sintetico.log" })
        {
            Assert.Contains("--> DB", File.ReadAllText(Muestra(muestra)), StringComparison.Ordinal);
            var evs = Procesar(muestra).Publicados;
            Assert.DoesNotContain(evs, e => e.Service == "sql" || e.Method == "SQL" || e.Texto("dst")!.StartsWith("sql", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void Tcli_ConSniffer_OmiteLoQueElSnifferYaVeEnHttpPlano()
    {
        var sin = Procesar("Tcli-muestra.log", sniffer: false).Publicados;
        var con = Procesar("Tcli-muestra.log", sniffer: true).Publicados;
        // Fuera: la petición gate->tcli (1) y las 2 llamadas tcli->extn (HTTP plano que el sniffer ve). Quedan SL y Crystal.
        Assert.Equal(sin.Count - 3, con.Count);
        Assert.DoesNotContain(con, e => e.Service is "extn" or "tcli");
        Assert.Contains(con, e => e.Service == "servicelayer");
        Assert.Contains(con, e => e.Service == "crpt");
    }

    [Fact]
    public void Auth_AtribuyeLasDosLlamadasASl_ConUrlSinHostNiValores()
    {
        var evs = Procesar("Auth-muestra.log").Publicados;
        Assert.Equal(3, evs.Count);                               // petición gate->auth + 2 Svcl (los 7 saltos a DB no se emiten)
        var sl = evs.Where(e => e.Service == "servicelayer").OrderBy(e => e.Real("ts")).ToList();
        Assert.Equal(2, sl.Count);
        Assert.All(sl, e =>
        {
            Assert.Equal("auth", e.Texto("src_proc"));
            Assert.Equal("POST", e.Method);
        });
        Assert.Equal("/b1s/v1/LicenseService_GetInstallationNumber", sl[0].Url);
        Assert.Equal(15802d, sl[0].Real("dur"));
        Assert.Equal("/b1s/v1/CompanyService_LogLoginAction", sl[1].Url);
        Assert.Equal(7474d, sl[1].Real("dur"));
        var peticion = Assert.Single(evs, e => e.Service == "auth");
        Assert.Equal("gate", peticion.Texto("src_proc"));
        Assert.Equal("GET", peticion.Method);
        Assert.Equal("/auth/sp/login", peticion.Url);
        Assert.Equal(27194d, peticion.Real("dur"));
    }

    [Fact]
    public void PageGate_Y_ExtnInterno_NoSeEmiten_PeroGateExtnSi()
    {
        Assert.Empty(Procesar("Gate-muestra.log").Publicados);     // Page->Gate: lo cubre el access log de gate
        var extn = Procesar("Extn-muestra.log").Publicados;
        var e = Assert.Single(extn);                               // Gate->Extn; Tcli->Extn (lado servidor) y Extn->Extn no
        Assert.Equal("gate", e.Texto("src_proc"));
        Assert.Equal("/extn/ui-extensions.svc", e.Url);
        Assert.Equal(813d, e.Real("dur"));
    }

    [Fact]
    public void Sintetico_UneMultilinea_EnmascaraValores_YEmpareja()
    {
        var d = Procesar("sintetico.log");
        var evs = d.Publicados;
        var json = JsonSerializer.Serialize(evs.Select(e => e.SinInternos()));
        foreach (var secreto in new[] { "Secreto", "12345", "C001", "C002", "SECRETO", "ABC" })
        {
            Assert.DoesNotContain(secreto, json, StringComparison.Ordinal);
        }

        // la sentencia SQL multilínea (traza 1) y la función DAO con Args (traza 2) no producen nada
        Assert.DoesNotContain(evs, e => e.Texto("trace") == new string('1', 32) || e.Texto("trace") == new string('2', 32));

        // query y literales de la URL de la llamada a SL, sin valores
        var feign = Assert.Single(evs, e => e.Texto("trace") == new string('3', 32));
        Assert.Equal("GET", feign.Method);
        Assert.StartsWith("/CRD/o/{id}?$filter=", feign.Url, StringComparison.Ordinal);
        Assert.DoesNotContain("ABC", feign.Url, StringComparison.Ordinal);
        Assert.DoesNotContain("Secreto", feign.Url, StringComparison.Ordinal);

        // dos llamadas simultáneas con el mismo nombre en la misma traza: cada fin cierra un inicio (FIFO)
        var par = evs.Where(e => e.Texto("trace") == new string('4', 32)).OrderBy(e => e.Real("dur")).ToList();
        Assert.Equal(2, par.Count);
        Assert.Equal(new[] { 100d, 190d }, par.Select(e => e.Real("dur")!.Value).ToArray());
    }

    [Fact]
    public void MascaraUrl_QuitaHostYValoresDeQuery() =>
        Assert.Equal("/b1s/v1/Orders?$filter=?&$top=?", PerfTraceMask.Url("https://srv:50000/b1s/v1/Orders?$filter=CardName eq 'X'&$top=5"));

    // ------------------------------------------------------------------ ficheros: tail, rotación, backfill

    private string Fichero(string nombre) => Path.Combine(_tmp, nombre);

    private static string Par(string traza, string hora, int ms) =>
        $"2026-11-18 {hora} [{traza}] [Tcli --> Svcl] --- Tcli:> Start executing function: Method=OCRDFeign.get(..), URL=GET /CRD/o/{{id}}\n" +
        $"2026-11-18 {hora} [{traza}] [Tcli <-- Svcl] --- Tcli:> Finished executing function OCRDFeign.get(..) in [ {ms} ]ms\n";

    [Fact]
    public void Tail_ArrancaDesdeElFinal_SigueLoNuevo_Rota_YSobreviveATruncado()
    {
        var f1 = Fichero("perf-trace-Tcli-2026-11-18-0.log");
        File.WriteAllText(f1, Par(new string('a', 32), "10:00:00.000", 5));          // histórico: no se emite
        var d = new Destino();
        var w = new PerfTraceLogWatcher(d, _tmp, null, null, false, () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0, TimeZoneInfo.Utc);
        w.Escanear();
        Assert.Empty(d.Publicados);

        File.AppendAllText(f1, Par(new string('b', 32), "10:00:01.000", 7));
        w.Escanear();
        Assert.Equal(7d, Assert.Single(d.Publicados).Real("dur"));

        // línea a medias: no se publica hasta que llega el resto
        File.AppendAllText(f1, "2026-11-18 10:00:02.000 [" + new string('c', 32) + "] [Tcli --> Svcl] --- Tcli:> Start exec");
        w.Escanear();
        File.AppendAllText(f1, "uting function: Method=OCRDFeign.get(..), URL=GET /x\n2026-11-18 10:00:02.050 [" + new string('c', 32) +
                               "] [Tcli <-- Svcl] --- Tcli:> Finished executing function OCRDFeign.get(..) in [ 50 ]ms\n");
        w.Escanear();
        Assert.Equal(2, d.Publicados.Count);

        // rotación: aparece el fichero -1 (y el del día siguiente): se lee desde el principio
        File.WriteAllText(Fichero("perf-trace-Tcli-2026-11-18-1.log"), Par(new string('d', 32), "10:00:03.000", 9));
        File.WriteAllText(Fichero("perf-trace-Auth-2026-11-19-0.log"), Par(new string('e', 32), "00:00:01.000", 11));
        w.Escanear();
        Assert.Equal(4, d.Publicados.Count);
        Assert.Equal(3, w.NumFicheros);

        // truncado del fichero: vuelve a leer desde 0
        File.WriteAllText(f1, Par(new string('f', 32), "10:05:00.000", 13));
        w.Escanear();
        Assert.Equal(13d, d.Publicados.Last().Real("dur"));
    }

    [Fact]
    public void Backfill_Acotado_SoloEmiteLoReciente()
    {
        var f1 = Fichero("perf-trace-Tcli-2026-11-18-0.log");
        File.WriteAllText(f1, Par(new string('a', 32), "09:00:00.000", 1) + Par(new string('b', 32), "09:59:30.000", 2));
        var ahora = new DateTimeOffset(2026, 11, 18, 10, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds() / 1000.0;
        var d = new Destino();
        var w = new PerfTraceLogWatcher(d, _tmp, new PerfTraceOptions { BackfillSeconds = 120 }, null, false, () => ahora, TimeZoneInfo.Utc);
        File.SetLastWriteTimeUtc(f1, new DateTime(2026, 11, 18, 10, 0, 0, DateTimeKind.Utc));
        w.Escanear();
        Assert.Equal(2d, Assert.Single(d.Publicados).Real("dur"));
    }

    [Fact]
    public void SinPareja_SeCuenta_YElFinHuerfanoSePublicaConSuDuracion()
    {
        var d = new Destino();
        var w = new PerfTraceLogWatcher(d, ".", null, null, false, () => 0, TimeZoneInfo.Utc);
        w.ProcesarLinea("2026-11-18 10:00:00.500 [" + new string('a', 32) + "] [Tcli <-- Svcl] --- Tcli:> Finished executing function OCRDFeign.get(..) in [ 500 ]ms");
        var e = Assert.Single(d.Publicados);
        Assert.Equal(1, w.SinPareja);
        Assert.Equal(500d, e.Real("dur"));
        Assert.Equal(e.Real("te")!.Value - 0.5, e.Real("ts")!.Value, 3);
    }

    // ------------------------------------------------------------------ config y origen declarado

    [Fact]
    public void Config_SnifferPorDefectoNo_PerfTraceSi_YSeConservaAlReescribir()
    {
        var c = DetectorConfig.Leer("""{"name":"x","capture":{"mode":"auto"}}""");
        Assert.False(c.Capture.Sniffer);
        Assert.True(c.PerfTrace.Enabled);
        Assert.Equal(0, c.PerfTrace.BackfillSeconds);
        var c2 = DetectorConfig.Leer("""{"capture":{"sniffer":true},"perf_trace":{"enabled":false,"backfill_seconds":600,"errors":false}}""");
        Assert.True(c2.Capture.Sniffer);
        Assert.False(c2.PerfTrace.Enabled);
        var vuelta = DetectorConfig.Leer(c2.Serializar());
        Assert.True(vuelta.Capture.Sniffer);
        Assert.Equal(600, vuelta.PerfTrace.BackfillSeconds);
        Assert.False(vuelta.PerfTrace.Errors);
    }

    private static List<KeyValuePair<string, string>> Cab(params (string, string)[] h) => h.Select(x => new KeyValuePair<string, string>(x.Item1, x.Item2)).ToList();

    [Theory]
    [InlineData("httpd.exe", "Tcli", "tcli", "httpd.exe")]
    [InlineData("httpd.exe", "Auth", "auth", "httpd.exe")]
    [InlineData(null, "Tcli", "tcli", null)]
    [InlineData("", "Auth", "auth", null)]
    [InlineData("curl.exe", "Tcli", "curl.exe", null)]               // el proceso medido manda si no es el balanceador ni vacío
    public void OrigenDeclarado_ReemplazaVacioOHttpd_PeroNoUnProcesoRealmenteMedido(string? proc, string cabecera, string esperado, string? hop)
    {
        var ev = new Evento { ["src_proc"] = proc };
        FlowEngine.AplicarOrigenDeclarado(ev, Cab(("Host", "x"), ("X-B1-OriginComponent", cabecera)));
        Assert.Equal(esperado, ev.Texto("src_proc"));
        Assert.Equal(hop, ev.Texto("src_hop"));
        Assert.Equal(esperado != proc?.ToLowerInvariant() && proc != "curl.exe" ? "X-B1-OriginComponent" : null, ev.Texto("origin_via"));
    }

    [Fact]
    public void OrigenDeclarado_SinCabeceraOConValorExtrano_NoCambiaNada()
    {
        var a = new Evento { ["src_proc"] = "httpd.exe" };
        FlowEngine.AplicarOrigenDeclarado(a, Cab(("Host", "x")));
        Assert.Equal("httpd.exe", a.Texto("src_proc"));
        var b = new Evento { ["src_proc"] = "httpd.exe" };
        FlowEngine.AplicarOrigenDeclarado(b, Cab(("X-B1-OriginComponent", "<script>alert(1)</script>")));
        Assert.Equal("httpd.exe", b.Texto("src_proc"));
    }

    // ------------------------------------------------------------------ errores de Service Layer (ADR 0005)

    private static List<Evento> UltimaVersion(Destino d) =>
        d.Publicados.GroupBy(e => e.Id).Select(g => g.Last()).OrderBy(e => e.Id).ToList();

    private static PerfTraceLogWatcher Vigilante(Destino d, PerfTraceOptions? opc = null) =>
        new(d, ".", opc, null, false, () => 0, TimeZoneInfo.Utc);

    private const string TrazaFallo = "0000000000000000a1b2c3d4e5f60e01";
    private const string TrazaBien = "0000000000000000a1b2c3d4e5f60e02";

    private void VerificarMarcas(List<Evento> evs)
    {
        var fallo = evs.Where(e => e.Texto("trace") == TrazaFallo).ToList();
        var sl = Assert.Single(fallo, e => e.Service == "servicelayer");
        Assert.Equal("Service Layer -2038", sl.Texto("err"));
        Assert.Equal("hilo", sl.Texto("err_via"));                  // la línea de error lleva «[]»: unida por el hilo
        var msg = sl.Texto("err_msg")!;
        Assert.Contains("OSDA.KeyVal1", msg);
        Assert.DoesNotContain("SECRETO", msg);                      // el valor entre comillas simples se enmascara
        Assert.Contains("'?'", msg);
        Assert.Contains("inferred by thread", sl.Texto("note"));
        Assert.Contains("0.1-9902-exec-2", sl.Texto("note"));
        var peticion = Assert.Single(fallo, e => e.Service == "tcli");
        Assert.Equal("Service Layer -2038", peticion.Texto("err"));

        // la traza que fue bien no se toca (misma función Feign `all`, otro hilo)
        Assert.All(evs.Where(e => e.Texto("trace") == TrazaBien), e => Assert.False(e.ContainsKey("err")));
        // y el error del exportador y el del hilo sin petición abierta no se inventan
        Assert.Equal(2, evs.Count(e => e.ContainsKey("err")));
    }

    [Fact]
    public void ErrorSl_PerfTracePrimero_SeMarcaPorHiloConUnaActualizacion()
    {
        var d = new Destino();
        var w = Vigilante(d);
        w.ProcesarLinea(File.ReadAllText(Muestra("Tcli-error-sl-perf.log")));
        w.Vaciar();
        var antes = d.Publicados.Count;
        Assert.DoesNotContain(d.Publicados, e => e.ContainsKey("err"));
        w.ProcesarLineaServicio("tcli", File.ReadAllText(Muestra("Tcli-error-sl-svc.log")));
        Assert.Equal(antes + 2, d.Publicados.Count);                // dos actualizaciones: la llamada Feign y la petición
        VerificarMarcas(UltimaVersion(d));
        Assert.Equal(2, w.ErroresSinTraza);                         // exportador OTLP + excepción en un hilo sin petición
        Assert.Equal(2, w.ErroresMarcados);
    }

    [Fact]
    public void ErrorSl_LogDeErroresPrimero_SeMarcaAlPublicar()
    {
        var d = new Destino();
        var w = Vigilante(d);
        w.ProcesarLineaServicio("tcli", File.ReadAllText(Muestra("Tcli-error-sl-svc.log")));
        w.ProcesarLinea(File.ReadAllText(Muestra("Tcli-error-sl-perf.log")));
        w.Vaciar();
        VerificarMarcas(UltimaVersion(d));
        Assert.Equal(d.Publicados.Count, UltimaVersion(d).Count);   // sin actualizaciones: se marcó antes de publicar
    }

    [Fact]
    public void ErrorSl_ConTrazaEnLaCabecera_SeUneSinInferir()
    {
        var d = new Destino();
        var w = Vigilante(d);
        w.ProcesarLinea(File.ReadAllText(Muestra("Tcli-error-sl-perf.log")));
        w.Vaciar();
        w.ProcesarLineaServicio("tcli",
            "2026-11-18 16:21:22.205 [" + TrazaBien + "] ERROR 1 2 --- [x-1] c.s.X : exception\n" +
            "com.sap.b1.svcl.client.ServiceLayerException: Internal error (-2038)");
        var sl = UltimaVersion(d).Single(e => e.Texto("trace") == TrazaBien && e.Service == "servicelayer" && e.Texto("fn")!.StartsWith("OQUTFeign", StringComparison.Ordinal));
        Assert.Equal("traza", sl.Texto("err_via"));
        Assert.Equal("Service Layer -2038", sl.Texto("err"));
        Assert.DoesNotContain("inferred by thread", sl.Texto("note"));
        // la llamada anterior de la misma traza (SDA, terminó 55 ms antes pero con otro método) también queda dentro de la ventana; solo una cumple el método de la pila si lo hubiera
        Assert.Equal(1, UltimaVersion(d).Count(e => e.Texto("trace") == TrazaBien && e.Service == "servicelayer" && e.ContainsKey("err")));
    }

    [Fact]
    public void ErrorSl_ConOpcionErrorsDesactivada_NoSeMarcaNada()
    {
        var d = new Destino();
        var w = Vigilante(d, new PerfTraceOptions { Errors = false });
        w.ProcesarLinea(File.ReadAllText(Muestra("Tcli-error-sl-perf.log")));
        w.Vaciar();
        w.ProcesarLineaServicio("tcli", File.ReadAllText(Muestra("Tcli-error-sl-svc.log")));
        Assert.DoesNotContain(d.Publicados, e => e.ContainsKey("err"));
    }

    [Fact]
    public void ErrorNoSl_SoloMarcaLaPeticionConLaClase_SinElMensajeDelUsuario()
    {
        var d = new Destino();
        var w = Vigilante(d);
        w.ProcesarLinea(File.ReadAllText(Muestra("Tcli-error-sl-perf.log")));
        w.Vaciar();
        w.ProcesarLineaServicio("tcli",
            "2026-11-18 16:21:22.100 [" + TrazaBien + "] DEBUG 1 2 --- [t-9] o.s.w.f.CommonsRequestLoggingFilter  : Before request [GET /x]\n" +
            "2026-11-18 16:21:22.205 [] ERROR 1 2 --- [t-9] c.s.b1.web.core.WebExceptionHandler  : exception\n" +
            "java.lang.NumberFormatException: For input string: \"VALOR-DEL-USUARIO\"");
        var evs = UltimaVersion(d).Where(e => e.ContainsKey("err")).ToList();
        var p = Assert.Single(evs);
        Assert.Equal("tcli", p.Service);
        Assert.Equal("tcli: NumberFormatException", p.Texto("err"));
        Assert.Equal("java.lang.NumberFormatException", p.Texto("err_msg"));
        Assert.DoesNotContain("VALOR-DEL-USUARIO", string.Join("|", p.Select(kv => kv.Value?.ToString())));
    }
}
