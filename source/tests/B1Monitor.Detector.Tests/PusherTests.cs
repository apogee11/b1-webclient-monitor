using System.Text.Json;
using B1Monitor.Contracts;
using B1Monitor.Detector.Core.Availability;
using B1Monitor.Detector.Core.Push;
using B1Monitor.Detector.Core.Store;
using B1Monitor.Detector.Tests.Support;

namespace B1Monitor.Detector.Tests;

/// <summary>A8: port de tests/test_pusher.py y del contrato congelado de POST /api/ingest.</summary>
public sealed class PusherTests : IAsyncLifetime
{
    private const string Token = "test-token-0001";
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "b1mon_push_" + Guid.NewGuid().ToString("N")[..8]);
    private EventStore _almacen = null!;
    private LocalStore _local = null!;
    private ReceptorIngest _rx = null!;
    private Pusher _pusher = null!;
    private readonly List<string> _avisos = new();

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_tmp);
        _almacen = new EventStore(Path.Combine(_tmp, "d.sqlite"));
        _local = new LocalStore(800, 5_000_000, null, _almacen);
        _rx = new ReceptorIngest();
        _pusher = Crear(_rx.Url);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        _pusher.Dispose();
        await _rx.DisposeAsync();
        _almacen.Dispose();
        try
        {
            Directory.Delete(_tmp, true);
        }
        catch (IOException)
        {
            // temporal
        }
    }

    private Pusher Crear(string url, Action<PushOptions>? ajustar = null, IAvailSource? avail = null)
    {
        var opc = new PushOptions { BackendUrl = url, AllowInsecureHttp = url.StartsWith("http://", StringComparison.Ordinal) };
        ajustar?.Invoke(opc);
        return new Pusher("det-x", _almacen, Token, new Dictionary<string, ServicioCatalogo>(), opc, "9.9.9-test", _local, avail,
            _avisos.Add);
    }

    private static Evento Ev(long id, string estado, long? status = null, string servicio = "tcli", string url = "/x") => new()
    {
        ["id"] = id, ["kind"] = "http", ["ts"] = 1700000000.0 + id, ["service"] = servicio, ["state"] = estado, ["status"] = status,
        ["method"] = "GET", ["url"] = url, ["trace"] = id.ToString("x32"),
    };

    private static MuestraRecursos Muestra(double t) => new() { T = t, Sys = new RecursosSistema { Cpu = 1.0 } };

    [Fact]
    public async Task HttpPendiente_SeReenviaAlTerminar_YLosRecursosSoloSeEnvianUnaVez()
    {
        _local.Publish(Ev(1, "pending"));
        _local.Broadcast("res", Muestra(1700000000));
        Assert.True(await _pusher.EmpujarUnaVezAsync());
        var b0 = _rx.Ultima.Json();
        Assert.Equal(new long[] { 1 }, b0.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("local_id").GetInt64()));
        Assert.Equal("pending", b0.GetProperty("events")[0].GetProperty("state").GetString());
        Assert.Equal(1, b0.GetProperty("res").GetArrayLength());

        // sin cambios: lote vacío (latido) y la muestra NO se reenvía
        Assert.True(await _pusher.EmpujarUnaVezAsync());
        var b1 = _rx.Ultima.Json();
        Assert.Equal(0, b1.GetProperty("events").GetArrayLength());
        Assert.Equal(0, b1.GetProperty("res").GetArrayLength());

        // el http termina: se reenvía como actualización de la misma identidad
        _local.Publish(Ev(1, "done", 200));
        Assert.True(await _pusher.EmpujarUnaVezAsync());
        var e2 = _rx.Ultima.Json().GetProperty("events")[0];
        Assert.Equal(1, e2.GetProperty("local_id").GetInt64());
        Assert.Equal("done", e2.GetProperty("state").GetString());
        Assert.Equal(200, e2.GetProperty("status").GetInt32());

        Assert.True(await _pusher.EmpujarUnaVezAsync());
        Assert.Equal(0, _rx.Ultima.Json().GetProperty("events").GetArrayLength());     // y no se reenvía más
    }

    [Fact]
    public async Task SinAck_ConservaLosCursores_YReintentaElMismoLote()
    {
        _local.Publish(Ev(1, "done", 200));
        _local.Broadcast("res", Muestra(1700000000));
        _rx.Estado = 500;
        Assert.False(await _pusher.EmpujarUnaVezAsync());
        Assert.Equal(0, _almacen.GetLastPushedId());
        Assert.Equal("backend answered 500", _pusher.Status()["last_error"]);
        _rx.Estado = 200;
        Assert.True(await _pusher.EmpujarUnaVezAsync());
        var ultimo = _rx.Ultima.Json();
        Assert.Equal(new long[] { 1 }, ultimo.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("local_id").GetInt64()));
        Assert.Equal(1, ultimo.GetProperty("res").GetArrayLength());
        Assert.Equal(1, _almacen.GetLastPushedId());
        Assert.True(await _pusher.EmpujarUnaVezAsync());
        var vacio = _rx.Ultima.Json();
        Assert.Equal(0, vacio.GetProperty("events").GetArrayLength());
        Assert.Equal(0, vacio.GetProperty("res").GetArrayLength());
    }

    [Fact]
    public async Task BackendCaido_ReintentaSinPerdidaNiDuplicados()
    {
        await _rx.DisposeAsync();                                   // el backend desaparece
        _rx = new ReceptorIngest();                                 // otro puerto: la URL antigua ya no responde
        for (var i = 1; i <= 5; i++)
        {
            _local.Publish(Ev(i, "done", 200));
        }
        var caido = Crear("http://127.0.0.1:" + PuertosLibres.Obtener() + "/api/ingest");
        Assert.False(await caido.EmpujarUnaVezAsync());
        Assert.NotNull(caido.Status()["last_error"]);
        Assert.Equal(0, _almacen.GetLastPushedId());

        var vivo = Crear(_rx.Url);
        for (var i = 6; i <= 8; i++)
        {
            _local.Publish(Ev(i, "done", 200));
        }
        Assert.True(await vivo.EmpujarUnaVezAsync());
        Assert.True(await vivo.EmpujarUnaVezAsync());
        var ids = _rx.Recibidas.SelectMany(p => p.Json().GetProperty("events").EnumerateArray()).Select(e => e.GetProperty("local_id").GetInt64()).ToList();
        Assert.Equal(Enumerable.Range(1, 8).Select(i => (long)i), ids);
        Assert.Equal(8, _almacen.GetLastPushedId());
        caido.Dispose();
        vivo.Dispose();
    }

    [Fact]
    public async Task SinEventos_EnviaLatidoVacio()
    {
        Assert.True(await _pusher.EmpujarUnaVezAsync());
        var j = _rx.Ultima.Json();
        Assert.Equal(0, j.GetProperty("events").GetArrayLength());
        Assert.Equal(0, j.GetProperty("res").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, j.GetProperty("avail").ValueKind);
        Assert.Equal(JsonValueKind.Object, j.GetProperty("services").ValueKind);
    }

    [Fact]
    public async Task Cabeceras_ContentLengthSinChunked_BearerYContrato()
    {
        _local.Publish(Ev(1, "done", 200));
        Assert.True(await _pusher.EmpujarUnaVezAsync());
        var p = _rx.Ultima;
        Assert.Equal("Bearer " + Token, p.Cabecera("authorization"));
        Assert.StartsWith("application/json", p.Cabecera("content-type"));
        Assert.Equal(p.Cuerpo.Length.ToString(), p.Cabecera("content-length"));
        Assert.Null(p.Cabecera("transfer-encoding"));
        Assert.Equal("1", p.Cabecera("x-monitor-contract"));
        Assert.Equal("9.9.9-test", p.Cabecera("x-detector-version"));
        Assert.Equal("/api/ingest", p.Ruta);
    }

    [Fact]
    public async Task EventosDeSesion_VanCompletos_YElRestoComoResumen()
    {
        var login = Ev(1, "done", 200, "servicelayer", "/b1s/v1/Login");
        login["method"] = "POST";
        login["req_body"] = new Dictionary<string, object?> { ["data"] = "{\"CompanyDB\":\"DEMO\"}" };
        var normal = Ev(2, "done", 200);
        normal["req_body"] = new Dictionary<string, object?> { ["data"] = "no debe viajar" };
        _local.Publish(login);
        _local.Publish(normal);
        Assert.True(await _pusher.EmpujarUnaVezAsync());
        var eventos = _rx.Ultima.Json().GetProperty("events");
        Assert.True(eventos[0].TryGetProperty("req_body", out _));
        Assert.False(eventos[1].TryGetProperty("req_body", out _));
        Assert.Equal("det-x", eventos[1].GetProperty("detector").GetString());
    }

    [Fact]
    public async Task Disponibilidad_SeAdjuntaEnCadaLote()
    {
        var snap = new AvailSnapshot { T = 10, Interval = 5, Targets = { new AvailTarget { K = "a", Svc = "tcli", Port = 9902, Label = "tcli", Up = true, Since = 1 } } };
        var conAvail = Crear(_rx.Url, avail: new FuenteFija(snap));
        Assert.True(await conAvail.EmpujarUnaVezAsync());
        Assert.True(await conAvail.EmpujarUnaVezAsync());
        foreach (var p in _rx.Recibidas)
        {
            Assert.Equal("a", p.Json().GetProperty("avail").GetProperty("targets")[0].GetProperty("k").GetString());
        }
        conAvail.Dispose();
    }

    private sealed class FuenteFija(AvailSnapshot s) : IAvailSource
    {
        public AvailSnapshot? Snapshot() => s;
    }

    [Fact]
    public async Task EventosPurgadosSinConfirmar_GeneranAviso()
    {
        using var peq = new EventStore(Path.Combine(_tmp, "peq.sqlite"), 100);
        for (var i = 1; i <= 200; i++)
        {
            peq.Put(Ev(i, "done", 200));
        }
        Assert.True(peq.GetPurgeStats().PurgedUnackedTotal > 0);
        using var p = new Pusher("det-x", peq, Token, new Dictionary<string, ServicioCatalogo>(), new PushOptions { BackendUrl = _rx.Url, AllowInsecureHttp = true },
            "1", null, null, _avisos.Add);
        Assert.True(await p.EmpujarUnaVezAsync());
        Assert.Contains(_avisos, a => a.Contains("WARNING", StringComparison.Ordinal) && a.Contains("purged", StringComparison.Ordinal));
    }

    [Fact]
    public void HttpSinPermiso_NoSeAdmite()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Crear("http://127.0.0.1:1/api/ingest", o => o.AllowInsecureHttp = false));
        Assert.Contains("allow_insecure_http", ex.Message);
    }

    [Fact]
    public async Task UrlVacia_NoEmpujaNada()
    {
        using var p = Crear("");
        Assert.False(p.Habilitado);
        p.Iniciar();
        await Task.Delay(100);
        p.Detener();
        Assert.Empty(_rx.Recibidas);
    }

    [Theory]
    [InlineData(1, 2.0)]
    [InlineData(2, 4.0)]
    [InlineData(6, 60.0)]
    [InlineData(7, 60.0)]
    [InlineData(30, 60.0)]
    public void Backoff_EsExponencialConTopeYJitter(int fallos, double esperadoSinJitter)
    {
        Assert.Equal(esperadoSinJitter, Pusher.Backoff(fallos, 0.0));
        Assert.Equal(esperadoSinJitter + 0.5, Pusher.Backoff(fallos, 0.5));
    }

    [Fact]
    public async Task BucleEnSegundoPlano_VaciaLaColaYSePara()
    {
        for (var i = 1; i <= 3; i++)
        {
            _local.Publish(Ev(i, "done", 200));
        }
        using var p = Crear(_rx.Url, o => o.IntervalSeconds = 0.2);
        p.Iniciar();
        var limite = DateTime.UtcNow.AddSeconds(10);
        while (_almacen.GetLastPushedId() < 3 && DateTime.UtcNow < limite)
        {
            await Task.Delay(50);
        }
        p.Detener();
        Assert.Equal(3, _almacen.GetLastPushedId());
        var n = _rx.Recibidas.Count;
        await Task.Delay(400);
        Assert.Equal(n, _rx.Recibidas.Count);            // parado: no sigue enviando
    }

    [Theory]
    [InlineData("servicelayer", "POST", "/b1s/v1/Login", true)]
    [InlineData("servicelayer", "POST", "/b1s/v1/Logout", true)]
    [InlineData("servicelayer", "GET", "/b1s/v1/Login", false)]
    [InlineData("tcli", "GET", "/tcli/service/data/user.svc", true)]
    [InlineData("tcli", "GET", "/tcli/co/list", false)]
    [InlineData("auth", "POST", "/auth/auth/logout", true)]
    [InlineData("auth", "POST", "/auth/auth/LogOut/?x=1", true)]
    [InlineData("auth", "POST", "/auth/auth/login", false)]
    [InlineData("auth", "GET", "/auth/auth/logout", false)]
    public void SessionRelevante_CoincideConElPython(string svc, string metodo, string url, bool esperado)
    {
        var ev = Ev(1, "done", 200, svc, url);
        ev["method"] = metodo;
        Assert.Equal(esperado, Pusher.SessionRelevante(ev));
        ev["state"] = "pending";
        Assert.False(Pusher.SessionRelevante(ev));
    }

    // ------------------------------------------------------------------ TLS
    [Fact]
    public async Task Tls_AutofirmadoSinPin_SeRechaza_ConLaHuellaCorrecta_SeAcepta_ConOtra_SeRechaza()
    {
        using var cert = CertificadosPrueba.Autofirmado();
        await using var rxTls = new ReceptorIngest(cert);
        var huella = B1Monitor.Common.Tls.ValidacionTls.Huella(cert);
        _local.Publish(Ev(1, "done", 200));

        using var sinPin = Crear(rxTls.Url);
        Assert.False(await sinPin.EmpujarUnaVezAsync());
        Assert.Empty(rxTls.Recibidas);
        Assert.Contains("SSL", (string)sinPin.Status()["last_error"]!, StringComparison.OrdinalIgnoreCase);

        using var otra = Crear(rxTls.Url, o => o.PinnedSha256 = new string('a', 64));
        Assert.False(await otra.EmpujarUnaVezAsync());
        Assert.Empty(rxTls.Recibidas);

        using var buena = Crear(rxTls.Url, o => o.PinnedSha256 = huella.ToUpperInvariant());
        Assert.True(await buena.EmpujarUnaVezAsync());
        Assert.Single(rxTls.Recibidas);
        Assert.Equal("Bearer " + Token, rxTls.Ultima.Cabecera("authorization"));
        Assert.Equal(1, _almacen.GetLastPushedId());
    }

    [Fact]
    public async Task Tls_ConCaPropia_SeAcepta()
    {
        using var cert = CertificadosPrueba.Autofirmado();
        await using var rxTls = new ReceptorIngest(cert);
        var rutaCa = Path.Combine(_tmp, "ca.cer");
        File.WriteAllBytes(rutaCa, cert.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Cert));
        using var p = Crear(rxTls.Url, o => o.CaCert = rutaCa);
        Assert.True(await p.EmpujarUnaVezAsync());
    }

    [Fact]
    public void HuellaConFormatoMalo_SeRechazaAlCrear()
    {
        Assert.Throws<ArgumentException>(() => Crear("https://127.0.0.1:1/api/ingest", o => o.PinnedSha256 = "1234"));
    }
}
