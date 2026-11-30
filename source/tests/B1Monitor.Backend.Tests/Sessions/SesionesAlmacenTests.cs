using System.Text;
using System.Text.Json;
using B1Monitor.Backend.Core.Sessions;
using B1Monitor.Backend.Tests.Store;
using static B1Monitor.Backend.Tests.Sessions.EventosSesion;

namespace B1Monitor.Backend.Tests.Sessions;

/// <summary>B6: persistencia write-behind de sesiones (<c>sessions</c> / <c>session_touch</c>) y consulta histórica.</summary>
public class SesionesAlmacenTests
{
    private static IEnumerable<IReadOnlyDictionary<string, object?>> Ro(IEnumerable<Dictionary<string, object?>> f) => f;

    [Fact]
    public void DrainEscribeYSeCargaYRestauraIgual()
    {
        using var bd = new AlmacenPrueba(T + 1000);
        var tr = new SessionTracker(() => T);
        tr.Observe(LoginSl(T, "alice", "SBODemoES", "SID-ALICE-0001", 30));
        tr.Observe(GetSl(T + 5, "SID-ALICE-0001"));
        tr.Observe(Whoami(T + 10, Jwt(("sid", "sid-carol-0001")), "carol"));
        bd.Store.SessionsWrite(tr.Drain());
        Assert.Equal(2, bd.Escalar("SELECT COUNT(*) FROM sessions"));
        Assert.True(bd.Escalar("SELECT COUNT(*) FROM session_touch") >= 2);

        var cargadas = bd.Store.SessionsLoadRecent(T - 1);
        Assert.Equal(2, cargadas.Count);
        var tr2 = new SessionTracker(() => T);
        tr2.Restore(Ro(cargadas));
        var a = JsonSerializer.SerializeToElement(tr.Snapshot(T + 100));
        var b = JsonSerializer.SerializeToElement(tr2.Snapshot(T + 100));
        Assert.Equal(a.GetProperty("active_count").GetInt64(), b.GetProperty("active_count").GetInt64());
        var sl = b.GetProperty("servicelayer")[0];
        Assert.Equal(("alice", "SBODemoES", 2), (sl.GetProperty("user").GetString(), sl.GetProperty("company").GetString(), sl.GetProperty("req_count").GetInt32()));
        var web = b.GetProperty("webclient")[0];
        Assert.Equal(("carol", "SBODemoES"), (web.GetProperty("user").GetString(), web.GetProperty("company").GetString()));
        // lo restaurado sigue recibiendo actividad (por sha1 del id: el id crudo no se guardó, pero llega en cada petición)
        tr2.Observe(GetSl(T + 200, "SID-ALICE-0001"));
        Assert.Equal(3L, ((List<Dictionary<string, object?>>)tr2.Snapshot(T + 201)["servicelayer"]!)[0]["req_count"]);
    }

    [Fact]
    public void SinCambiosElSegundoDrainNoEscribeNada()
    {
        using var bd = new AlmacenPrueba(T + 1000);
        var tr = new SessionTracker(() => T);
        tr.Observe(LoginSl(T, "alice", "C", "SID-ALICE-0001"));
        bd.Store.SessionsWrite(tr.Drain());
        var antes = bd.Escalar("SELECT SUM(n) FROM session_touch");
        bd.Store.SessionsWrite(tr.Drain());
        bd.Store.SessionsWrite([], []);
        Assert.Equal(antes, bd.Escalar("SELECT SUM(n) FROM session_touch"));
    }

    [Fact]
    public void ElUpsertActualizaPeroConservaLoginTsYSumaLosToques()
    {
        using var bd = new AlmacenPrueba(T + 1000);
        var tr = new SessionTracker(() => T);
        tr.Observe(LoginSl(T, "alice", "C", "SID-ALICE-0001"));
        bd.Store.SessionsWrite(tr.Drain());
        tr.Observe(GetSl(T + 5, "SID-ALICE-0001"));
        tr.Observe(LogoutSl(T + 6, "SID-ALICE-0001"));
        bd.Store.SessionsWrite(tr.Drain());
        var f = bd.Consulta("SELECT login_ts,last_seen,req_count,ended_reason,ended_at FROM sessions")[0];
        Assert.Equal((T, T + 6, 3L, "logout", T + 6), ((double)f[0]!, (double)f[1]!, (long)f[2]!, (string)f[3]!, (double)f[4]!));
        Assert.Equal(1L, bd.Escalar("SELECT COUNT(*) FROM sessions"));
        Assert.Equal(3L, bd.Escalar("SELECT SUM(n) FROM session_touch"));      // login + get + la petición de logout (atribuida por cookie)
    }

    [Fact]
    public void SessionsAtReconstruyeLastSeenYReqCountDesdeLosToques()
    {
        using var bd = new AlmacenPrueba(T + 10000);
        var tr = new SessionTracker(() => T);
        var t0 = Math.Floor(T / 60) * 60 + 60;              // inicio de un minuto
        tr.Observe(LoginSl(t0 + 5, "alice", "C", "SID-ALICE-0001"));
        tr.Observe(GetSl(t0 + 20, "SID-ALICE-0001"));
        tr.Observe(GetSl(t0 + 130, "SID-ALICE-0001"));      // minuto +2
        tr.Observe(LogoutSl(t0 + 200, "SID-ALICE-0001"));
        bd.Store.SessionsWrite(tr.Drain());

        Assert.Empty(bd.Store.SessionsAt(t0 + 1));          // aún sin toques (login_ts > t)
        var r = Assert.Single(bd.Store.SessionsAt(t0 + 30));
        Assert.Equal((2L, t0 + 30, null), ((long)r["req_count"]!, (double)r["last_seen"]!, r["ended_reason"]));
        Assert.Equal(new[] { "skey", "wkey", "kind", "user" }, r.Keys.Take(4));
        Assert.DoesNotContain("lm", r.Keys);
        Assert.DoesNotContain("cnt", r.Keys);
        r = Assert.Single(bd.Store.SessionsAt(t0 + 100));    // el último toque fue en el minuto 0: last_seen = fin de ese minuto
        Assert.Equal(2L, r["req_count"]);
        Assert.Equal(t0 + 59.9, (double)r["last_seen"]!, 6);
        r = Assert.Single(bd.Store.SessionsAt(t0 + 150));    // 3 toques hasta t=150
        Assert.Equal(3L, r["req_count"]);
        Assert.Equal(t0 + 150, (double)r["last_seen"]!, 6);       // el last_seen guardado es posterior: se acota por t
        Assert.Null(r["ended_reason"]);                      // el logout (t0+200) es posterior
        r = Assert.Single(bd.Store.SessionsAt(t0 + 250));
        Assert.Equal(("logout", t0 + 200), ((string)r["ended_reason"]!, (double)r["ended_at"]!));
        Assert.Empty(bd.Store.SessionsAt(t0 + 250, 10));     // fuera de la ventana: last_seen (t0+130 en BD) < t - 10
    }

    [Fact]
    public void ViewsFromRowsDaLaMismaFormaQueSnapshot()
    {
        using var bd = new AlmacenPrueba(T + 10000);
        var tr = new SessionTracker(() => T);
        tr.Observe(LoginSl(T, "alice", "SBODemoES", "SID-ALICE-0001", 10));
        tr.Observe(Whoami(T + 1, Jwt(("sid", "sid-carol-0001")), "carol"));
        bd.Store.SessionsWrite(tr.Drain());
        var v = SessionTracker.ViewsFromRows(Ro(bd.Store.SessionsAt(T + 120)), T + 120);
        Assert.Equal(new[] { "server_time", "servicelayer", "webclient", "active_count" }, v.Keys);
        Assert.Equal(2L, v["active_count"]);
        var sl = ((List<Dictionary<string, object?>>)v["servicelayer"]!)[0];
        Assert.Equal(((List<Dictionary<string, object?>>)tr.Snapshot(T + 120)["servicelayer"]!)[0].Keys, sl.Keys);
        Assert.Equal(10.0, sl["timeout_min"]);
    }

    [Fact]
    public void NiElJwtNiLaContrasenaNiElSessionIdCrudoLlegaranANingunaParte()
    {
        const string sidSl = "SID-SECRETO-SL-0042";
        const string clave = "clave-secreta-de-prueba-XYZ";
        const string sidWeb = "sid-secreto-web-0099";
        var jwt = Jwt(("sid", sidWeb), ("sub", "u-1"), ("exp", T + 300));
        var bd = new AlmacenPrueba(T + 10000);
        string[] secretos = [sidSl, clave, sidWeb, jwt, jwt.Split('.')[1]];
        var salidas = new StringBuilder();
        try
        {
            var tr = new SessionTracker(() => T);
            var eventos = new[]
            {
                LoginSl(T, "alice", "SBODemoES", sidSl, 30, clave),
                GetSl(T + 1, sidSl),
                Whoami(T + 2, jwt, "carol"),
                LlamadaBearer(T + 3, "tcli", jwt),
                LogoutSl(T + 4, sidSl),
            };
            foreach (var ev in eventos)
            {
                tr.Observe(ev);
                salidas.Append(JsonSerializer.Serialize(ev["sess"] ?? ""));
            }
            salidas.Append(JsonSerializer.Serialize(tr.Snapshot(T + 10)));
            var d = tr.Drain();
            salidas.Append(JsonSerializer.Serialize(d.Rows)).Append(JsonSerializer.Serialize(d.Touches.Select(x => new object[] { x.Skey, x.Minute, x.N })));
            bd.Store.SessionsWrite(d);
            salidas.Append(JsonSerializer.Serialize(bd.Store.SessionsLoadRecent(0)));
            salidas.Append(JsonSerializer.Serialize(bd.Store.SessionsAt(T + 10)));
            salidas.Append(JsonSerializer.Serialize(SessionTracker.ViewsFromRows(Ro(bd.Store.SessionsAt(T + 10)), T + 10)));
            var texto = salidas.ToString();
            foreach (var s in secretos)
            {
                Assert.DoesNotContain(s, texto);
            }
            // ficheros SQLite y WAL (con el almacén aún abierto, y otra vez ya cerrado)
            void Revisar()
            {
                foreach (var ruta in new[] { bd.Ruta, bd.Ruta + "-wal" })
                {
                    if (!File.Exists(ruta))
                    {
                        continue;
                    }
                    using var f = new FileStream(ruta, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var ms = new MemoryStream();
                    f.CopyTo(ms);
                    var bytes = ms.ToArray();
                    foreach (var s in secretos)
                    {
                        Assert.True(bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(s)) < 0, $"{Path.GetFileName(ruta)} contiene un secreto");
                    }
                }
            }
            Revisar();
            Assert.True(File.Exists(bd.Ruta + "-wal") || File.Exists(bd.Ruta));
            bd.Store.Dispose();
            Revisar();
            // lo que sí hay: ids enmascarados
            Assert.Contains(SessionTracker.Mask(sidSl)!, texto);
        }
        finally
        {
            bd.Dispose();
        }
    }
}
