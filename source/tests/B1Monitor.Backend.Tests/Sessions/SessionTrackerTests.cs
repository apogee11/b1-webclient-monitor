using System.Text.Json;
using B1Monitor.Backend.Core.Sessions;
using B1Monitor.Contracts;
using static B1Monitor.Backend.Tests.Sessions.EventosSesion;

namespace B1Monitor.Backend.Tests.Sessions;

/// <summary>B6: seguimiento de sesiones (SL y Web Client). Port de lo que ejercita <c>sessions.py</c>.</summary>
public class SessionTrackerTests
{
    private static List<Dictionary<string, object?>> Lista(Dictionary<string, object?> snap, string clave) =>
        ((List<Dictionary<string, object?>>)snap[clave]!);

    [Fact]
    public void ElLoginDeServiceLayerCreaLaSesionYNoGuardaLaContrasena()
    {
        var tr = new SessionTracker(() => T + 5);
        var ev = LoginSl(T, "alice", "SBODemoES", "SID-ALICE-0001", 30);
        tr.Observe(ev);
        Assert.Equal(SessionTracker.Mask("SID-ALICE-0001"), Sess(ev));
        var snap = tr.Snapshot(T + 60);
        var s = Assert.Single(Lista(snap, "servicelayer"));
        Assert.Equal("alice", s["user"]);
        Assert.Equal("SBODemoES", s["company"]);
        Assert.Equal(1L, s["req_count"]);
        Assert.Equal(true, s["active"]);
        Assert.Equal(1800 - 60L, s["seconds_left"]);
        Assert.Equal(60L, s["age_s"]);
        Assert.Equal(SessionTracker.Mask("SID-ALICE-0001"), s["session_id"]);
        var json = JsonSerializer.Serialize(snap);
        Assert.DoesNotContain("clave-secreta-de-prueba", json);
        Assert.DoesNotContain("SID-ALICE-0001", json);
        Assert.Equal(new[] { "server_time", "servicelayer", "webclient", "active_count" }, snap.Keys);
        Assert.Equal(new[]
        {
            "kind", "session_id", "user", "company", "b1_version", "timeout_min", "login_ts", "last_seen", "expires_at",
            "ended_at", "seconds_left", "active", "ended_reason", "age_s", "idle_s", "req_count",
        }, s.Keys);
    }

    [Fact]
    public void ElIdEnmascaradoTienePrefijoYSha1Corto()
    {
        // sha1("abcdefghij") = 4d53d2b9e1a4a3ee... (se calcula aparte; aquí se comprueba la forma)
        var m = SessionTracker.Mask("abcdefghij")!;
        Assert.Matches("^abcdef\\.\\.\\.[0-9a-f]{8}$", m);
        Assert.Equal(m, SessionTracker.Mask("abcdefghij"));
        Assert.NotEqual(m, SessionTracker.Mask("abcdefghik"));
        Assert.Null(SessionTracker.Mask(null));
        Assert.Null(SessionTracker.Mask(""));
        Assert.StartsWith("ab...", SessionTracker.Mask("ab"));
    }

    [Fact]
    public void UnLoginFallidoOSinCuerpoNoCreaSesion()
    {
        var tr = new SessionTracker(() => T);
        tr.Observe(E(T, "servicelayer", "POST", "/b1s/v1/Login", 401, null, Cuerpo(new { UserName = "x" }), Cuerpo(new { error = 1 })));
        tr.Observe(E(T, "servicelayer", "POST", "/b1s/v1/Login", 200, null, Cuerpo(new { UserName = "x" }),
            new Dictionary<string, object?> { ["enc_kind"] = "b64", ["data"] = "AAAA" }));
        tr.Observe(E(T, "servicelayer", "POST", "/b1s/v1/Login", 200, null, null,
            new Dictionary<string, object?> { ["enc_kind"] = "text", ["data"] = "{no json" }));
        tr.Observe(E(T, "servicelayer", "POST", "/b1s/v1/Login", 200, null, null, Cuerpo(new { SessionId = 42 })));    // no texto
        Assert.Empty(Lista(tr.Snapshot(T), "servicelayer"));
    }

    [Fact]
    public void SoloSeObservanEventosHttpTerminados()
    {
        var tr = new SessionTracker(() => T);
        var a = LoginSl(T, "a", "C", "SID-A-1");
        a["state"] = "active";
        var b = LoginSl(T, "b", "C", "SID-B-1");
        b["kind"] = "flow";
        tr.Observe(a);
        tr.Observe(b);
        Assert.Empty(Lista(tr.Snapshot(T), "servicelayer"));
        Assert.Null(Sess(a));
    }

    [Fact]
    public void LaCookieB1SessionAtribuyeYCuentaYUnaDesconocidaSoloEtiqueta()
    {
        var tr = new SessionTracker(() => T);
        tr.Observe(LoginSl(T, "alice", "C", "SID-ALICE-0001"));
        var g = GetSl(T + 10, "SID-ALICE-0001");
        tr.Observe(g);
        Assert.Equal(SessionTracker.Mask("SID-ALICE-0001"), Sess(g));
        var ajena = GetSl(T + 11, "SID-NADIE-9");
        tr.Observe(ajena);
        Assert.Equal(SessionTracker.Mask("SID-NADIE-9"), Sess(ajena));
        var s = Assert.Single(Lista(tr.Snapshot(T + 20), "servicelayer"));
        Assert.Equal(2L, s["req_count"]);
        Assert.Equal(T + 10, s["last_seen"]);
        Assert.Equal(10L, s["idle_s"]);
    }

    [Fact]
    public void ElPerfilDelWebClientCreaLaSesionPorSidDelJwt()
    {
        var tr = new SessionTracker(() => T);
        var token = Jwt(("sid", "sid-carol-0001"), ("sub", "u1"), ("exp", T + 300));
        var ev = Whoami(T, token, "carol");
        tr.Observe(ev);
        Assert.Equal(SessionTracker.Mask("sid-carol-0001"), Sess(ev));
        var w = Assert.Single(Lista(tr.Snapshot(T + 10), "webclient"));
        Assert.Equal(("carol", "SBODemoES", "Chrome", 1L), ((string)w["user"]!, (string)w["company"]!, (string)w["browser"]!, (long)w["req_count"]!));
        Assert.Equal(SessionTracker.Mask("sid-carol-0001"), w["session_key"]);
        Assert.Equal(7L, w["user_id"]);
        // el token se renueva (mismo sid): sigue siendo la misma sesión
        tr.Observe(Whoami(T + 60, Jwt(("sid", "sid-carol-0001"), ("exp", T + 900)), "carol"));
        w = Assert.Single(Lista(tr.Snapshot(T + 70), "webclient"));
        Assert.Equal(2L, w["req_count"]);
        Assert.Equal(T, w["login_ts"]);
        Assert.DoesNotContain(token, JsonSerializer.Serialize(tr.Snapshot(T)));
    }

    [Fact]
    public void ElEsquemaSaleDeLaCabeceraSiLaRespuestaNoLoTraeYElNavegadorDelUserAgent()
    {
        var tr = new SessionTracker(() => T);
        tr.Observe(Whoami(T, Jwt(("sid", "s-dave")), "dave", UaEdge, schema: null, cabEsquema: "SBOHeader"));
        var w = Assert.Single(Lista(tr.Snapshot(T), "webclient"));
        Assert.Equal(("SBOHeader", "Edge"), ((string)w["schema"]!, (string)w["browser"]!));
    }

    [Fact]
    public void SinSidUsaSubYLosJwtInvalidosNoCreanNada()
    {
        Assert.Equal("solo-sub", SessionTracker.JwtSid("Bearer " + Jwt(("sub", "solo-sub"))));
        Assert.Equal("a", SessionTracker.JwtSid("bearer " + Jwt(("sid", "a"), ("sub", "b"))));
        Assert.Equal("b", SessionTracker.JwtSid("Bearer " + Jwt(("sid", ""), ("sub", "b"))));
        Assert.Null(SessionTracker.JwtSid(null));
        Assert.Null(SessionTracker.JwtSid("Basic abc"));
        Assert.Null(SessionTracker.JwtSid("Bearer x.y"));
        Assert.Null(SessionTracker.JwtSid("Bearer aaa.@@@@.x"));
        Assert.Null(SessionTracker.JwtSid("Bearer " + Jwt(("sid", 12345L))));       // claim no textual
        Assert.Null(SessionTracker.JwtSid("Bearer " + Jwt(("otro", "1"))));
        Assert.Null(SessionTracker.JwtSid("Bearer aaa.WyJubyJd.x"));                 // payload ["no"]: no es objeto
    }

    [Fact]
    public void LlamadasConBearerSeEtiquetanSoloEnLosServiciosDeLaLista()
    {
        var tr = new SessionTracker(() => T);
        var token = Jwt(("sid", "sid-carol-0001"));
        tr.Observe(Whoami(T, token, "carol"));
        foreach (var svc in new[] { "tcli", "auth", "noti", "extn", "anly", "rept", "servicelayer" })
        {
            var ev = LlamadaBearer(T + 1, svc, token);
            tr.Observe(ev);
            Assert.Equal(SessionTracker.Mask("sid-carol-0001"), Sess(ev));
        }
        var fuera = LlamadaBearer(T + 2, "sld", token);
        tr.Observe(fuera);
        Assert.Null(Sess(fuera));
        var w = Assert.Single(Lista(tr.Snapshot(T + 3), "webclient"));
        Assert.Equal(8L, w["req_count"]);
    }

    [Fact]
    public void UnEventoYaEtiquetadoNoSeVuelveAContar()
    {
        var tr = new SessionTracker(() => T);
        tr.Observe(LoginSl(T, "a", "C", "SID-A-1"));
        var g = GetSl(T + 1, "SID-A-1");
        g["sess"] = "ya";
        tr.Observe(g);
        Assert.Equal("ya", Sess(g));
        Assert.Equal(1L, Assert.Single(Lista(tr.Snapshot(T + 2), "servicelayer"))["req_count"]);
    }

    [Fact]
    public void ElLogoutDeServiceLayerCierraPorCookieSoloSiTieneExito()
    {
        var tr = new SessionTracker(() => T);
        tr.Observe(LoginSl(T, "alice", "C", "SID-ALICE-0001"));
        tr.Observe(LogoutSl(T + 10, "SID-ALICE-0001", 401));
        Assert.Equal(true, Lista(tr.Snapshot(T + 11), "servicelayer")[0]["active"]);
        tr.Observe(LogoutSl(T + 12, "SID-NADIE", 204));                       // desconocida
        tr.Observe(LogoutSl(T + 13, "SID-ALICE-0001", 200));
        var s = Lista(tr.Snapshot(T + 20), "servicelayer")[0];
        Assert.Equal(("logout", false, 0L), ((string)s["ended_reason"]!, (bool)s["active"]!, (long)s["seconds_left"]!));
        Assert.Equal(T + 13, s["ended_at"]);
    }

    [Fact]
    public void ElLogoutDelWebClientCierraLaSesionMasRecienteSinImportarMayusculasNiQuery()
    {
        var tr = new SessionTracker(() => T);
        tr.Observe(Whoami(T, Jwt(("sid", "s-uno")), "uno"));
        tr.Observe(Whoami(T + 10, Jwt(("sid", "s-dos")), "dos"));
        tr.Observe(LogoutWeb(T + 20, "/auth/auth/logout", metodo: "GET"));           // GET: no
        tr.Observe(LogoutWeb(T + 21, "/auth/auth/logout", 500));                      // fallido: no
        tr.Observe(LogoutWeb(T + 22, "/auth/auth/login"));                            // no es logout
        Assert.All(Lista(tr.Snapshot(T + 23), "webclient"), w => Assert.Null(w["ended_reason"]));
        tr.Observe(LogoutWeb(T + 30, "/auth/auth/logout?x=1"));
        var ws = Lista(tr.Snapshot(T + 31), "webclient").ToDictionary(w => (string)w["user"]!);
        Assert.Equal("logout", ws["dos"]["ended_reason"]);
        Assert.Null(ws["uno"]["ended_reason"]);
        tr.Observe(LogoutWeb(T + 40, "/AUTH/Logout/", 204));
        Assert.All(Lista(tr.Snapshot(T + 41), "webclient"), w => Assert.Equal("logout", w["ended_reason"]));
        tr.Observe(LogoutWeb(T + 50));                                                // ya no hay activas: sin efecto
        Assert.Equal(2, Lista(tr.Snapshot(T + 51), "webclient").Count(w => w["ended_reason"] is "logout"));
    }

    [Fact]
    public void LaSesionCaducaPorInactividadSegunSuTipo()
    {
        var tr = new SessionTracker(() => T);
        tr.Observe(LoginSl(T, "bob", "C", "SID-BOB-2", 10));
        tr.Observe(Whoami(T, Jwt(("sid", "s-w")), "carol"));
        var a = tr.Snapshot(T + 599);
        Assert.Equal(2L, a["active_count"]);
        Assert.Equal(1L, Lista(a, "servicelayer")[0]["seconds_left"]);
        var b = tr.Snapshot(T + 600);                                 // justo al caducar SL (10 min)
        Assert.Equal(1L, b["active_count"]);
        var sl = Lista(b, "servicelayer")[0];
        Assert.Equal((false, T + 600, 0L), ((bool)sl["active"]!, (double)sl["ended_at"]!, (long)sl["seconds_left"]!));
        Assert.Equal(1L, tr.Snapshot(T + 1799)["active_count"]);
        Assert.Equal(0L, tr.Snapshot(T + 1800)["active_count"]);
        // actividad nueva reinicia la ventana
        tr.Observe(LlamadaBearer(T + 1700, "tcli", Jwt(("sid", "s-w"))));
        Assert.Equal(1L, tr.Snapshot(T + 3499)["active_count"]);
        Assert.Equal(0L, tr.Snapshot(T + 3500)["active_count"]);
    }

    [Fact]
    public void ElTimeoutDelLoginSeRespetaYSiFaltaOEsCeroSeUsan30Minutos()
    {
        var tr = new SessionTracker(() => T);
        tr.Observe(LoginSl(T, "a", "C", "SID-A-1", 0));
        tr.Observe(LoginSl(T, "b", "C", "SID-B-1", 15.5));
        var por = Lista(tr.Snapshot(T), "servicelayer").ToDictionary(s => (string)s["user"]!);
        Assert.Equal(30L, por["a"]["timeout_min"]);
        Assert.Equal(15.5, por["b"]["timeout_min"]);
        Assert.Equal(930L, por["b"]["seconds_left"]);
    }

    [Fact]
    public void ElLimiteDeSesionesExpulsaLasMenosRecientes()
    {
        var tr = new SessionTracker(() => T, maxSessions: 3);
        for (var i = 1; i <= 5; i++)
        {
            tr.Observe(LoginSl(T + i, "u" + i, "C", "SID-U" + i));
        }
        Assert.Equal(new[] { "u5", "u4", "u3" }, Lista(tr.Snapshot(T + 10), "servicelayer").Select(s => (string)s["user"]!));
        // un login repetido del mismo id sustituye a su sesión sin expulsar a otra
        tr.Observe(LoginSl(T + 6, "u5b", "C", "SID-U5"));
        Assert.Equal(new[] { "u5b", "u4", "u3" }, Lista(tr.Snapshot(T + 10), "servicelayer").Select(s => (string)s["user"]!));
        Assert.Equal(SessionTracker.MaxSessionsDefecto, 4000);
    }

    [Fact]
    public void ClearVaciaSesionesYPendientes()
    {
        var tr = new SessionTracker(() => T);
        tr.Observe(LoginSl(T, "a", "C", "SID-A-1"));
        tr.Clear();
        Assert.Empty(Lista(tr.Snapshot(T), "servicelayer"));
        var (rows, touches) = tr.Drain();
        Assert.Empty(rows);
        Assert.Empty(touches);
    }

    [Fact]
    public void SinTiemposEnElEventoSeUsaElRelojInyectado()
    {
        var reloj = T + 77;
        var tr = new SessionTracker(() => reloj);
        var ev = LoginSl(T, "a", "C", "SID-A-1");
        ev.Remove("te");
        ev.Remove("ts");
        tr.Observe(ev);
        Assert.Equal(T + 77, Lista(tr.Snapshot(T + 100), "servicelayer")[0]["login_ts"]);
        var cero = LoginSl(T, "b", "C", "SID-B-1");
        cero["te"] = 0L;
        tr.Observe(cero);                                                   // te 0 es falso: se usa ts
        Assert.Equal(T - 0.05, Lista(tr.Snapshot(T + 100), "servicelayer").Single(s => (string)s["user"]! == "b")["login_ts"]);
    }

    [Fact]
    public void LosToquesSeCuentanPorMinutoYElDrainVacia()
    {
        var tr = new SessionTracker(() => T);
        var t0 = Math.Floor(T / 60) * 60;                 // inicio de minuto
        tr.Observe(LoginSl(t0 + 5, "a", "C", "SID-A-1"));
        tr.Observe(GetSl(t0 + 30, "SID-A-1"));
        tr.Observe(GetSl(t0 + 65, "SID-A-1"));
        var (rows, touches) = tr.Drain();
        var fila = Assert.Single(rows);
        Assert.Equal(new[]
        {
            "skey", "wkey", "kind", "user", "company", "schema", "full_name", "browser", "b1_version", "user_id", "super_user",
            "developer_mode", "timeout_s", "login_ts", "last_seen", "ended_at", "ended_reason", "req_count", "ext", "ext_who",
        }, fila.Keys);
        Assert.Equal((3L, 1800L), ((long)fila["req_count"]!, (long)fila["timeout_s"]!));
        var m = (long)(t0 / 60);
        Assert.Equal(new[] { (SessionTracker.Mask("SID-A-1")!, m, 2L), (SessionTracker.Mask("SID-A-1")!, m + 1, 1L) },
            touches.OrderBy(x => x.Minute).ToArray());
        var (r2, t2) = tr.Drain();
        Assert.Empty(r2);
        Assert.Empty(t2);
        Assert.NotEqual("SID-A-1", fila["wkey"]);                           // la clave es un sha1, nunca el id crudo
        Assert.Matches("^[0-9a-f]{40}$", (string)fila["wkey"]!);
    }

    // ------------------------------------------------------------------ utilidades

    [Theory]
    [InlineData("A=1; B=2", "B", "2")]
    [InlineData("A=1;B = 2 ;C", "B", "2")]
    [InlineData("A=1; B=2=3", "B", "2=3")]
    [InlineData("A=1", "B", null)]
    [InlineData("", "A", null)]
    [InlineData(null, "A", null)]
    [InlineData("B1SESSIONX=zz; A", "B1SESSION", null)]
    public void CookieValueBuscaPorNombreExacto(string? cabecera, string nombre, string? esperado) =>
        Assert.Equal(esperado, SessionTracker.CookieValue(cabecera, nombre));

    [Theory]
    [InlineData(null, "Navegador")]
    [InlineData("", "Navegador")]
    [InlineData("curl/8.0", "Navegador")]
    [InlineData(UaChrome, "Chrome")]
    [InlineData(UaEdge, "Edge")]
    [InlineData(UaChrome + " OPR/100.0", "Opera")]
    [InlineData("Mozilla/5.0 Gecko/20100101 Firefox/121.0", "Firefox")]
    [InlineData("Mozilla/5.0 (Macintosh) AppleWebKit/605.1.15 Version/17.0 Safari/605.1.15", "Safari")]
    [InlineData("Mozilla/5.0 (Windows NT 6.1; Trident/7.0; rv:11.0) like Gecko", "IE")]
    [InlineData("Mozilla/5.0 CriOS/120.0 Mobile", "Chrome")]
    public void BrowserFromUaReconoceNavegadores(string? ua, string esperado) =>
        Assert.Equal(esperado, SessionTracker.BrowserFromUa(ua));

    [Fact]
    public void HGetEsInsensibleAMayusculasDevuelveLaPrimeraYTolerasObras()
    {
        var cab = Cab(("Content-Type", "a"), ("X-Dup", "1"), ("x-dup", "2"));
        Assert.Equal("a", PyUtil.HGet(cab, "content-type"));
        Assert.Equal("1", PyUtil.HGet(cab, "X-DUP"));
        Assert.Null(PyUtil.HGet(cab, "otra"));
        Assert.Null(PyUtil.HGet(null, "a"));
        Assert.Null(PyUtil.HGet("texto", "a"));
        Assert.Null(PyUtil.HGet(new List<object?> { 5L, "x", new List<object?> { "solo-una" } }, "x"));
    }

    [Fact]
    public void FloorDivYRoundSiguenAPython()
    {
        Assert.Equal(29999833.0, PyUtil.FloorDiv(1_799_990_000.0, 60));
        Assert.Equal(-1.0, PyUtil.FloorDiv(-0.5, 60));
        Assert.Equal(0.0, PyUtil.FloorDiv(59.99999999999999, 60));
        Assert.Equal(2L, PyUtil.Round(2.5));
        Assert.Equal(4L, PyUtil.Round(3.5));
        Assert.Equal(-2L, PyUtil.Round(-2.5));
    }
}
