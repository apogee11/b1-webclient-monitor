using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using B1Monitor.Contracts;

namespace B1Monitor.Backend.Core.Sessions;

/// <summary>
/// Usuarios conectados (port de <c>sessions.py</c>): dos tipos de sesión distintos leídos del tráfico ya capturado.
/// Service Layer: <c>POST .../Login</c> (UserName/CompanyDB en la petición; SessionId + SessionTimeout en la respuesta).
/// Web Client: <c>GET /tcli/service/data/user.svc</c> con <c>Authorization: Bearer &lt;JWT&gt;</c>; la clave es el claim
/// <c>sid</c>. El JWT completo, la contraseña y el SessionId crudo NO se guardan jamás: solo se decodifican en memoria
/// para leer <c>sid</c>; las sesiones se indexan por sha1 y su clave pública es el id enmascarado (<see cref="Mask"/>).
/// Persistencia write-behind con <see cref="Drain"/> / <see cref="Restore"/>. Cualquier fallo dentro de
/// <see cref="Observe"/> se descarta (como el <c>try/except</c> de Python).
/// </summary>
public sealed class SessionTracker
{
    public const double WebclientTimeoutS = 30 * 60;
    public const int SlDefaultTimeoutMin = 30;
    public const int MaxSessionsDefecto = 4000;

    /// <summary>Servicios (detrás de gate y el propio SL) donde el Bearer OIDC identifica la sesión Web Client.</summary>
    public static readonly IReadOnlySet<string> WebBearerSvcs = new HashSet<string>(StringComparer.Ordinal)
    {
        "tcli", "auth", "noti", "extn", "anly", "rept", "servicelayer",
    };

    private readonly object _lock = new();
    private readonly Func<double> _reloj;
    private readonly int _max;
    private readonly Dictionary<string, Estado> _sl = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Estado> _web = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Kind, string Key)> _dirty = new(StringComparer.Ordinal);
    private readonly Dictionary<(string, long), long> _touch = new();
    private long _seq;

    /// <param name="reloj">Epoch en segundos (sustituye a <c>time.time()</c>); por defecto el del sistema.</param>
    /// <param name="maxSessions">Límite por tipo (LRU por last_seen); 4000 como <c>MAX_SESSIONS</c>.</param>
    public SessionTracker(Func<double>? reloj = null, int maxSessions = MaxSessionsDefecto)
    {
        _reloj = reloj ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0);
        _max = maxSessions;
    }

    /// <summary>Estado mutable de una sesión (los campos de JSON se guardan como llegaron).</summary>
    private sealed class Estado
    {
        public long Seq;
        public string? Skey;
        public object? User, FullName, Company, CompanyName, Schema, UserId, B1Version;
        public string? Browser;
        public bool? SuperUser, DeveloperMode;
        public object? TimeoutMin;
        public double LoginTs, LastSeen;
        public double? EndedAt;
        public string? EndedReason;
        public long ReqCount;
    }

    public void Clear()
    {
        lock (_lock)
        {
            _sl.Clear();
            _web.Clear();
            _dirty.Clear();
            _touch.Clear();
        }
    }

    // ------------------------------------------------------------------ utilidades públicas (sessions.py)

    /// <summary>Id/token enmascarado: prefijo de <paramref name="keep"/> caracteres + sha1 corto (8 hex). Null si vacío.</summary>
    public static string? Mask(string? value, int keep = 6)
    {
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }
        var h = Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(value)))[..8];
        var prefijo = new StringBuilder();
        var n = 0;
        foreach (var r in value.EnumerateRunes())
        {
            if (n++ >= keep)
            {
                break;
            }
            prefijo.Append(r.ToString());
        }
        return prefijo + "..." + h;
    }

    /// <summary>
    /// <c>Authorization: Bearer &lt;JWT&gt;</c> -> claim <c>sid</c> (o <c>sub</c>) sin guardar el token ni verificar la firma.
    /// Null si no es Bearer, no tiene tres partes, no decodifica o el claim no es texto.
    /// </summary>
    public static string? JwtSid(string? bearerHeader)
    {
        if (bearerHeader is null || !bearerHeader.StartsWith("bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        var partes = bearerHeader[7..].Trim().Split('.');
        if (partes.Length != 3)
        {
            return null;
        }
        var bytes = PyUtil.Base64UrlTolerante(partes[1]);
        if (bytes is null)
        {
            return null;
        }
        try
        {
            using var doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }
            var claims = doc.RootElement;
            object? sid = claims.TryGetProperty("sid", out var a) ? ValorJson.Convertir(a) : null;
            object? sub = claims.TryGetProperty("sub", out var b) ? ValorJson.Convertir(b) : null;
            return PyUtil.Or(sid, sub) as string;     // un claim no textual (número...) = sin sid
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary><c>Cookie: A=1; B=2</c> -> valor de <paramref name="name"/>, o null.</summary>
    public static string? CookieValue(string? cookieHeader, string name)
    {
        if (string.IsNullOrEmpty(cookieHeader))
        {
            return null;
        }
        foreach (var raw in cookieHeader.Split(';'))
        {
            var part = raw.Trim();
            var i = part.IndexOf('=');
            if (i < 0)
            {
                continue;
            }
            if (part[..i].Trim() == name)
            {
                return part[(i + 1)..].Trim();
            }
        }
        return null;
    }

    /// <summary>User-Agent -> etiqueta corta (Edge antes que Chrome). Sin reconocer: «Navegador».</summary>
    public static string BrowserFromUa(string? ua)
    {
        if (string.IsNullOrEmpty(ua))
        {
            return "Navegador";
        }
        var low = ua.ToLowerInvariant();
        if (low.Contains("edg/") || low.Contains("edga/") || low.Contains("edgios/"))
        {
            return "Edge";
        }
        if (low.Contains("opr/") || low.Contains("opera"))
        {
            return "Opera";
        }
        if (low.Contains("firefox/") || low.Contains("fxios/"))
        {
            return "Firefox";
        }
        if (low.Contains("chrome/") || low.Contains("crios/"))
        {
            return "Chrome";
        }
        if (low.Contains("safari/"))
        {
            return "Safari";
        }
        if (low.Contains("trident/") || low.Contains("msie "))
        {
            return "IE";
        }
        return "Navegador";
    }

    private static string HKey(string value) => Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(value)));

    // ------------------------------------------------------------------ alimentación

    private void Put(Dictionary<string, Estado> d, string key, Estado s)
    {
        s.Seq = d.TryGetValue(key, out var viejo) ? viejo.Seq : ++_seq;     // reasignar una clave existente conserva su posición
        d[key] = s;
    }

    private void Mark(string kind, string key, Estado s, double? ts = null)
    {
        if (string.IsNullOrEmpty(s.Skey))
        {
            return;
        }
        _dirty[s.Skey] = (kind, key);
        if (ts is { } t)
        {
            var k = (s.Skey, (long)PyUtil.FloorDiv(t, 60));
            _touch[k] = _touch.GetValueOrDefault(k) + 1;
        }
    }

    private double Ts(Evento ev)
    {
        foreach (var campo in new[] { "te", "ts" })
        {
            if (ev.TryGetValue(campo, out var v) && PyUtil.EsNumero(v) && PyUtil.Truthy(v))
            {
                return PyUtil.Real(v);
            }
        }
        return _reloj();
    }

    private static bool StatusOk(Evento ev) => ev.TryGetValue("status", out var v) && PyUtil.EsNumero(v)
                                               && PyUtil.Real(v) is 200.0 or 204.0;

    /// <summary>
    /// Alimenta con un evento HTTP <c>done</c> COMPLETO (con cabeceras y cuerpos): detecta Login/Logout de Service Layer,
    /// el perfil del Web Client y su logout, y fija <c>ev["sess"]</c> (id enmascarado) en las peticiones de una sesión.
    /// </summary>
    public void Observe(Evento ev)
    {
        if (ev.Kind != "http" || ev.State != "done")
        {
            return;
        }
        try
        {
            string? svc = ev.Service, method = ev.Method;
            var url = ev.Url ?? "";
            if (svc == "servicelayer" && method == "POST")
            {
                if (url.Contains("/Logout", StringComparison.Ordinal))
                {
                    ObserveSlLogout(ev);
                }
                else if (url.Contains("/Login", StringComparison.Ordinal))
                {
                    ObserveSlLogin(ev);
                }
            }
            else if (svc == "tcli" && url.Contains("service/data/user.svc", StringComparison.Ordinal))
            {
                ObserveWebclientWhoami(ev);
            }
            else if (svc == "auth" && method == "POST"
                     && url.Split('?', 2)[0].TrimEnd('/').ToLowerInvariant().EndsWith("logout", StringComparison.Ordinal))
            {
                ObserveWebclientLogout(ev);
            }
            Attribute(ev);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // como el `except Exception: pass` de Python: un evento raro nunca debe romper la ingesta
        }
    }

    private void ObserveSlLogin(Evento ev)
    {
        var resObj = PyUtil.BodyJson(ev.GetValueOrDefault("res_body"));
        if (!PyUtil.Truthy(resObj))
        {
            return;     // login fallido o cuerpo no capturado
        }
        if (resObj is not IDictionary<string, object?> res)
        {
            throw new InvalidOperationException("respuesta no objeto");     // AttributeError en Python: aborta todo Observe
        }
        if (!PyUtil.Truthy(res.Get("SessionId")))
        {
            return;
        }
        var sidObj = res.Get("SessionId");
        var reqObj = PyUtil.BodyJson(ev.GetValueOrDefault("req_body"));
        IDictionary<string, object?> req;
        if (!PyUtil.Truthy(reqObj))
        {
            req = new Dictionary<string, object?>();
        }
        else if (reqObj is IDictionary<string, object?> rd)
        {
            req = rd;
        }
        else
        {
            throw new InvalidOperationException("petición no objeto");
        }
        if (sidObj is not string sid)
        {
            throw new InvalidOperationException("SessionId no texto");
        }
        var ts = Ts(ev);
        var key = HKey(sid);
        object? timeout = res.Get("SessionTimeout");
        var timeoutMin = PyUtil.Truthy(timeout) && PyUtil.EsNumero(timeout) ? timeout : (object)(long)SlDefaultTimeoutMin;
        lock (_lock)
        {
            var s = new Estado
            {
                Skey = Mask(sid),
                User = req.Get("UserName"),
                Company = req.Get("CompanyDB"),
                B1Version = res.Get("Version"),
                TimeoutMin = timeoutMin,
                LoginTs = ts,
                LastSeen = ts,
                ReqCount = 1,      // el propio Login cuenta; Attribute no vuelve a sumar
            };
            Put(_sl, key, s);
            Mark("servicelayer", key, s, ts);
            Evict(_sl);
        }
        ev["sess"] = Mask(sid);       // el Login aún no lleva cookie B1SESSION
    }

    private void ObserveSlLogout(Evento ev)
    {
        if (!StatusOk(ev))
        {
            return;
        }
        var sid = CookieValue(PyUtil.HGet(ev.GetValueOrDefault("req_headers"), "cookie"), "B1SESSION");
        if (string.IsNullOrEmpty(sid))
        {
            return;
        }
        var ts = Ts(ev);
        var key = HKey(sid);
        lock (_lock)
        {
            if (_sl.TryGetValue(key, out var s))
            {
                s.EndedReason = "logout";
                s.EndedAt = ts;
                Mark("servicelayer", key, s);
            }
        }
    }

    private void ObserveWebclientLogout(Evento ev)
    {
        if (!StatusOk(ev))
        {
            return;
        }
        var ts = Ts(ev);
        lock (_lock)
        {
            // Best-effort: la petición de logout de `auth` no lleva cabeceras comunes con user.svc; se asume que es
            // la sesión Web Client activa con la actividad más reciente (primera en caso de empate).
            KeyValuePair<string, Estado>? mejor = null;
            foreach (var kv in _web.OrderBy(kv => kv.Value.Seq))
            {
                if (kv.Value.EndedReason is null && (mejor is null || kv.Value.LastSeen > mejor.Value.Value.LastSeen))
                {
                    mejor = kv;
                }
            }
            if (mejor is not { } m)
            {
                return;
            }
            m.Value.EndedReason = "logout";
            m.Value.EndedAt = ts;
            Mark("webclient", m.Key, m.Value);
        }
    }

    private void ObserveWebclientWhoami(Evento ev)
    {
        var hdrs = ev.GetValueOrDefault("req_headers");
        var sid = JwtSid(PyUtil.HGet(hdrs, "authorization"));
        if (string.IsNullOrEmpty(sid))
        {
            return;
        }
        var resObj = PyUtil.BodyJson(ev.GetValueOrDefault("res_body"));
        if (!PyUtil.Truthy(resObj))
        {
            return;
        }
        if (resObj is not IDictionary<string, object?> res)
        {
            throw new InvalidOperationException("respuesta no objeto");
        }
        var dataObj = res.Get("data");
        if (!PyUtil.Truthy(dataObj))
        {
            return;
        }
        if (dataObj is not IDictionary<string, object?> data)
        {
            throw new InvalidOperationException("data no objeto");
        }
        if (!PyUtil.Truthy(data.Get("user")))
        {
            return;
        }
        var key = HKey(sid);
        var ts = Ts(ev);
        var browser = BrowserFromUa(PyUtil.HGet(hdrs, "user-agent"));
        lock (_lock)
        {
            if (!_web.TryGetValue(key, out var s))
            {
                s = new Estado { Skey = Mask(sid), LoginTs = ts };
                Put(_web, key, s);
            }
            s.User = data.Get("user");
            s.FullName = data.Get("fullName");
            s.CompanyName = data.Get("companyName");
            s.Schema = PyUtil.Or(data.Get("schema"), PyUtil.HGet(hdrs, "x-b1-companyschema"));
            s.UserId = data.Get("userId");
            s.SuperUser = PyUtil.Truthy(data.Get("isSuperUser"));
            s.DeveloperMode = PyUtil.Truthy(data.Get("developerMode"));
            s.B1Version = data.Get("b1Version");
            s.Browser = browser;
            s.LastSeen = ts;
            s.ReqCount++;
            Mark("webclient", key, s, ts);
            Evict(_web);
        }
        ev["sess"] = Mask(sid);
    }

    /// <summary>
    /// Fija <c>ev["sess"]</c> y toca last_seen/req_count de la sesión conocida. Prioridad: cookie B1SESSION (SL clásico) y
    /// después Bearer JWT sid (Web Client, incluidos los saltos a SL). Si Login/whoami ya etiquetaron, no vuelve a sumar.
    /// </summary>
    private void Attribute(Evento ev)
    {
        if (ev.TryGetValue("sess", out var ya) && PyUtil.Truthy(ya))
        {
            return;
        }
        var hdrs = ev.GetValueOrDefault("req_headers");
        var b1 = CookieValue(PyUtil.HGet(hdrs, "cookie"), "B1SESSION");
        if (!string.IsNullOrEmpty(b1))
        {
            ev["sess"] = Mask(b1);
            var ts = Ts(ev);
            var key = HKey(b1);
            lock (_lock)
            {
                if (_sl.TryGetValue(key, out var s))
                {
                    s.LastSeen = ts;
                    s.ReqCount++;
                    Mark("servicelayer", key, s, ts);
                }
            }
            return;
        }
        if (ev.Service is not { } svc || !WebBearerSvcs.Contains(svc))
        {
            return;
        }
        var sid = JwtSid(PyUtil.HGet(hdrs, "authorization"));
        if (string.IsNullOrEmpty(sid))
        {
            return;
        }
        ev["sess"] = Mask(sid);
        var k2 = HKey(sid);
        var ts2 = Ts(ev);
        lock (_lock)
        {
            if (_web.TryGetValue(k2, out var s))
            {
                s.LastSeen = ts2;      // cualquier petición con el mismo sid reinicia la ventana de inactividad
                s.ReqCount++;
                Mark("webclient", k2, s, ts2);
            }
        }
    }

    private void Evict(Dictionary<string, Estado> d)
    {
        if (d.Count <= _max)
        {
            return;
        }
        foreach (var kv in d.OrderBy(kv => kv.Value.LastSeen).ThenBy(kv => kv.Value.Seq).Take(d.Count - _max).ToList())
        {
            d.Remove(kv.Key);
        }
    }

    // ------------------------------------------------------------------ persistencia (write-behind)

    /// <summary>Filas de <c>sessions</c> modificadas y toques <c>(skey, minuto, n)</c> acumulados desde la última llamada.</summary>
    public (List<Dictionary<string, object?>> Rows, List<(string Skey, long Minute, long N)> Touches) Drain()
    {
        lock (_lock)
        {
            var rows = new List<Dictionary<string, object?>>();
            foreach (var (skey, (kind, key)) in _dirty)
            {
                var web = kind == "webclient";
                if (!(web ? _web : _sl).TryGetValue(key, out var s))
                {
                    continue;
                }
                rows.Add(new Dictionary<string, object?>
                {
                    ["skey"] = skey,
                    ["wkey"] = key,
                    ["kind"] = kind,
                    ["user"] = s.User,
                    ["company"] = web ? PyUtil.Or(s.Schema, s.CompanyName, s.Company) : s.Company,
                    ["schema"] = s.Schema,
                    ["full_name"] = s.FullName,
                    ["browser"] = s.Browser,
                    ["b1_version"] = s.B1Version,
                    ["user_id"] = s.UserId is null ? null : PyUtil.Str(s.UserId),
                    ["super_user"] = s.SuperUser == true ? 1L : 0L,
                    ["developer_mode"] = s.DeveloperMode == true ? 1L : 0L,
                    ["timeout_s"] = web ? (long)WebclientTimeoutS : (long)Math.Truncate(TimeoutMinNum(s) * 60),
                    ["login_ts"] = s.LoginTs,
                    ["last_seen"] = s.LastSeen,
                    ["ended_at"] = s.EndedAt,
                    ["ended_reason"] = s.EndedReason,
                    ["req_count"] = s.ReqCount,
                    ["ext"] = 0L,
                    ["ext_who"] = null,       // columnas heredadas, sin uso
                });
            }
            var touches = _touch.Select(kv => (kv.Key.Item1, kv.Key.Item2, kv.Value)).ToList();
            _dirty.Clear();
            _touch.Clear();
            return (rows, touches);
        }
    }

    /// <summary>Recarga sesiones guardadas (arranque). Las filas sin <c>wkey</c> se ignoran.</summary>
    public void Restore(IEnumerable<IReadOnlyDictionary<string, object?>> rows)
    {
        lock (_lock)
        {
            foreach (var r in rows)
            {
                if (!r.TryGetValue("wkey", out var wk) || wk is not string key || key.Length == 0)
                {
                    continue;
                }
                var s = RowToState(r);
                Put(r.GetValueOrDefault("kind") as string == "servicelayer" ? _sl : _web, key, s);
            }
        }
    }

    private static double TimeoutMinNum(Estado s) =>
        PyUtil.Truthy(s.TimeoutMin) && PyUtil.EsNumero(s.TimeoutMin) ? PyUtil.Real(s.TimeoutMin) : SlDefaultTimeoutMin;

    private static object? Col(IReadOnlyDictionary<string, object?> r, string k) => r.GetValueOrDefault(k);

    private static double Requerido(IReadOnlyDictionary<string, object?> r, string k) =>
        r.TryGetValue(k, out var v) ? PyUtil.Real(v) : throw new KeyNotFoundException(k);

    private static Estado RowToState(IReadOnlyDictionary<string, object?> r)
    {
        var s = new Estado
        {
            Skey = r.TryGetValue("skey", out var sk) ? sk as string : throw new KeyNotFoundException("skey"),
            User = Col(r, "user"),
            FullName = Col(r, "full_name"),
            Browser = Col(r, "browser") as string,
            B1Version = Col(r, "b1_version"),
            LoginTs = Requerido(r, "login_ts"),
            LastSeen = Requerido(r, "last_seen"),
            EndedAt = Col(r, "ended_at") is { } ea ? PyUtil.Real(ea) : null,
            EndedReason = Col(r, "ended_reason") as string,
            ReqCount = Col(r, "req_count") is { } rc && PyUtil.Truthy(rc) ? (long)PyUtil.Real(rc) : 0,
            TimeoutMin = (PyUtil.Truthy(Col(r, "timeout_s")) ? PyUtil.Real(Col(r, "timeout_s")) : SlDefaultTimeoutMin * 60.0) / 60.0,
        };
        if (Col(r, "kind") as string == "servicelayer")
        {
            s.Company = Col(r, "company");
        }
        else
        {
            s.Schema = PyUtil.Or(Col(r, "schema"), Col(r, "company"));
            s.CompanyName = null;
            s.UserId = Col(r, "user_id");
            s.SuperUser = PyUtil.Truthy(Col(r, "super_user"));
            s.DeveloperMode = PyUtil.Truthy(Col(r, "developer_mode"));
        }
        return s;
    }

    // ------------------------------------------------------------------ lectura (API)

    /// <summary>Filas de BD (reconstruidas para el instante <paramref name="now"/>) -> misma forma que <see cref="Snapshot"/>.</summary>
    public static Dictionary<string, object?> ViewsFromRows(IEnumerable<IReadOnlyDictionary<string, object?>> rows, double now)
    {
        var sl = new List<Dictionary<string, object?>>();
        var web = new List<Dictionary<string, object?>>();
        foreach (var r in rows)
        {
            var s = RowToState(r);
            if (Col(r, "kind") as string == "servicelayer")
            {
                sl.Add(SlView(s, now));
            }
            else
            {
                web.Add(WebView(s, now));
            }
        }
        return Armar(now, sl, web);
    }

    /// <summary>Quién está (o estuvo) conectado en <paramref name="now"/> (reloj del tracker si es null).</summary>
    public Dictionary<string, object?> Snapshot(double? now = null)
    {
        var n = now ?? _reloj();
        List<Dictionary<string, object?>> sl, web;
        lock (_lock)
        {
            sl = _sl.Values.OrderBy(s => s.Seq).Select(s => SlView(s, n)).ToList();
            web = _web.Values.OrderBy(s => s.Seq).Select(s => WebView(s, n)).ToList();
        }
        return Armar(n, sl, web);
    }

    private static Dictionary<string, object?> Armar(double now, List<Dictionary<string, object?>> sl,
        List<Dictionary<string, object?>> web)
    {
        // sort(key=last_seen, reverse=True) de Python es estable: los empates conservan el orden de inserción
        var sl2 = sl.OrderByDescending(v => (double)v["last_seen"]!).ToList();
        var web2 = web.OrderByDescending(v => (double)v["last_seen"]!).ToList();
        return new Dictionary<string, object?>
        {
            ["server_time"] = now,
            ["servicelayer"] = sl2,
            ["webclient"] = web2,
            ["active_count"] = (long)(sl2.Count(v => (bool)v["active"]!) + web2.Count(v => (bool)v["active"]!)),
        };
    }

    private static double? EndedAtDe(Estado s, bool loggedOut, double expiresAt, bool active)
    {
        if (loggedOut)
        {
            return s.EndedAt is { } e && e != 0 ? e : s.LastSeen;
        }
        return active ? null : expiresAt;
    }

    private static Dictionary<string, object?> SlView(Estado s, double now)
    {
        var timeoutS = TimeoutMinNum(s) * 60;
        var loggedOut = s.EndedReason == "logout";
        var expires = loggedOut ? s.LastSeen : s.LastSeen + timeoutS;
        var active = !loggedOut && now < expires;
        return new Dictionary<string, object?>
        {
            ["kind"] = "servicelayer",
            ["session_id"] = s.Skey,
            ["user"] = s.User,
            ["company"] = s.Company,
            ["b1_version"] = s.B1Version,
            ["timeout_min"] = s.TimeoutMin,
            ["login_ts"] = s.LoginTs,
            ["last_seen"] = s.LastSeen,
            ["expires_at"] = expires,
            ["ended_at"] = EndedAtDe(s, loggedOut, expires, active),
            ["seconds_left"] = loggedOut ? 0L : Math.Max(0L, PyUtil.Round(expires - now)),
            ["active"] = active,
            ["ended_reason"] = s.EndedReason,
            ["age_s"] = Math.Max(0L, PyUtil.Round(now - s.LoginTs)),
            ["idle_s"] = Math.Max(0L, PyUtil.Round(now - s.LastSeen)),
            ["req_count"] = s.ReqCount,
        };
    }

    private static Dictionary<string, object?> WebView(Estado s, double now)
    {
        var loggedOut = s.EndedReason == "logout";
        var expires = loggedOut ? s.LastSeen : s.LastSeen + WebclientTimeoutS;
        var active = !loggedOut && now < expires;
        return new Dictionary<string, object?>
        {
            ["kind"] = "webclient",
            ["session_key"] = s.Skey,
            ["user"] = s.User,
            ["full_name"] = s.FullName,
            ["company"] = PyUtil.Or(s.Schema, s.CompanyName, s.Company),       // misma clave que CompanyDB de SL
            ["schema"] = s.Schema,
            ["user_id"] = s.UserId,
            ["super_user"] = s.SuperUser,
            ["developer_mode"] = s.DeveloperMode,
            ["b1_version"] = s.B1Version,
            ["browser"] = PyUtil.Truthy(s.Browser) ? s.Browser : "Navegador",
            ["login_ts"] = s.LoginTs,
            ["last_seen"] = s.LastSeen,
            ["expires_at"] = expires,
            ["ended_at"] = EndedAtDe(s, loggedOut, expires, active),
            ["seconds_left"] = loggedOut ? 0L : Math.Max(0L, PyUtil.Round(expires - now)),
            ["active"] = active,
            ["ended_reason"] = s.EndedReason,
            ["age_s"] = Math.Max(0L, PyUtil.Round(now - s.LoginTs)),
            ["idle_s"] = Math.Max(0L, PyUtil.Round(now - s.LastSeen)),
            ["req_count"] = s.ReqCount,
        };
    }
}
