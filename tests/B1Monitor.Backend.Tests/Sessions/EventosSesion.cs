using System.Text;
using System.Text.Json;
using B1Monitor.Contracts;

namespace B1Monitor.Backend.Tests.Sessions;

/// <summary>Eventos y JWT SINTÉTICOS (firma «x», contraseñas y ids de mentira) para probar las sesiones.</summary>
public static class EventosSesion
{
    public const double T = 1_799_990_000.0;
    public const string UaChrome = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";
    public const string UaEdge = UaChrome + " Edg/120.0.0.0";

    private static string B64(object o) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(o))).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static string Jwt(params (string K, object V)[] claims) =>
        B64(new { alg = "none", typ = "JWT" }) + "." + B64(claims.ToDictionary(c => c.K, c => c.V)) + ".x";

    public static Dictionary<string, object?> Cuerpo(object o) =>
        new() { ["enc_kind"] = "text", ["data"] = JsonSerializer.Serialize(o), ["truncated"] = false };

    public static List<object?> Cab(params (string K, string V)[] pares) =>
        pares.Select(p => (object?)new List<object?> { p.K, p.V }).ToList();

    public static Evento E(double t, string svc, string metodo, string url, long status = 200, List<object?>? cab = null,
        object? req = null, object? res = null)
    {
        var ev = new Evento
        {
            ["kind"] = "http", ["state"] = "done", ["service"] = svc, ["method"] = metodo, ["url"] = url, ["status"] = status,
            ["ts"] = t - 0.05, ["te"] = t, ["req_headers"] = cab ?? [],
        };
        if (req is not null)
        {
            ev["req_body"] = req;
        }
        if (res is not null)
        {
            ev["res_body"] = res;
        }
        return ev;
    }

    public static Evento LoginSl(double t, string user, string empresa, string sid, object? timeout = null, string password = "clave-secreta-de-prueba") =>
        E(t, "servicelayer", "POST", "/b1s/v1/Login", 200, null,
            Cuerpo(new Dictionary<string, object?> { ["UserName"] = user, ["Password"] = password, ["CompanyDB"] = empresa }),
            Cuerpo(new Dictionary<string, object?> { ["SessionId"] = sid, ["Version"] = "1000190", ["SessionTimeout"] = timeout ?? 30 }));

    public static Evento GetSl(double t, string sid) =>
        E(t, "servicelayer", "GET", "/b1s/v1/Items", 200, Cab(("Cookie", "ROUTEID=.node1; B1SESSION=" + sid)));

    public static Evento LogoutSl(double t, string sid, long status = 204) =>
        E(t, "servicelayer", "POST", "/b1s/v1/Logout", status, Cab(("cookie", "B1SESSION=" + sid)));

    public static Evento Whoami(double t, string token, string user, string ua = UaChrome, string? schema = "SBODemoES",
        string? cabEsquema = null)
    {
        var data = new Dictionary<string, object?>
        {
            ["user"] = user, ["fullName"] = user + " Apellido", ["companyName"] = "Demo SA", ["userId"] = 7L,
            ["isSuperUser"] = false, ["developerMode"] = false, ["b1Version"] = "1000190",
        };
        if (schema is not null)
        {
            data["schema"] = schema;
        }
        var cab = new List<(string, string)> { ("Authorization", "Bearer " + token), ("User-Agent", ua) };
        if (cabEsquema is not null)
        {
            cab.Add(("X-B1-CompanySchema", cabEsquema));
        }
        return E(t, "tcli", "GET", "/tcli/service/data/user.svc", 200, Cab(cab.ToArray()), null,
            Cuerpo(new Dictionary<string, object?> { ["data"] = data }));
    }

    public static Evento LlamadaBearer(double t, string svc, string token, string url = "/tcli/co/list") =>
        E(t, svc, "POST", url, 200, Cab(("authorization", "Bearer " + token)));

    public static Evento LogoutWeb(double t, string url = "/auth/auth/logout", long status = 200, string metodo = "POST") =>
        E(t, "auth", metodo, url, status);

    public static string? Sess(Evento ev) => ev.TryGetValue("sess", out var v) ? v as string : null;
}
