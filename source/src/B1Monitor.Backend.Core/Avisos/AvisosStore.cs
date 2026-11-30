using System.Net.Mail;
using MimeKit;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace B1Monitor.Backend.Core.Avisos;

public sealed class AvisoInvalidoException(string mensaje) : ArgumentException(mensaje);

/// <summary>Ajustes SMTP. <see cref="Password"/> solo vive en memoria del backend: nunca sale por la API ni al log.</summary>
public sealed record SmtpAjustes(string Host, int Port, string Seguridad, string Usuario, string Remitente, string? Password);

/// <summary><paramref name="Recovery"/>: además del aviso, recibe el «restablecido» de los tipos que tiene marcados.</summary>
public sealed record Destinatario(string Email, bool Downtime, bool HighUsage, bool Recovery);

/// <summary>
/// SMTP + destinatarios (<c>avisos.json</c>, junto a <c>runtime_settings.json</c>). La contraseña se guarda con DPAPI
/// (ámbito máquina, mismo mecanismo que la contraseña del PFX). Límite: con ese ámbito cualquier proceso local con acceso de
/// lectura al fichero puede descifrarla; la barrera real es la ACL de la carpeta de datos. ADR 0008.
/// </summary>
public sealed class AvisosStore
{
    private static readonly byte[] Entropia = Encoding.UTF8.GetBytes("B1Monitor.Avisos.Smtp.v1");
    private readonly object _lock = new();
    private readonly string _ruta;
    private SmtpAjustes? _smtp;
    private List<Destinatario> _dest = [];

    public AvisosStore(string ruta)
    {
        _ruta = ruta;
        Cargar();
    }

    public SmtpAjustes? Smtp { get { lock (_lock) { return _smtp; } } }

    public IReadOnlyList<Destinatario> Destinatarios { get { lock (_lock) { return [.. _dest]; } } }

    /// <summary>Vista para la API: nunca host, puerto, seguridad, usuario ni contraseña (ni has_password).</summary>
    public Dictionary<string, object?> Vista()
    {
        lock (_lock)
        {
            return new Dictionary<string, object?>
            {
                ["smtp"] = new Dictionary<string, object?> { ["configured"] = _smtp is not null, ["sender"] = _smtp?.Remitente },
                ["recipients"] = _dest.Select(d => new Dictionary<string, object?> { ["email"] = d.Email, ["downtime"] = d.Downtime, ["high_usage"] = d.HighUsage, ["recovery"] = d.Recovery }).ToList(),
            };
        }
    }

    /// <summary>Valida el SMTP del cuerpo. Hay que reenviar TODOS los campos: una contraseña vacía no conserva la guardada (ADR 0008).</summary>
    public static SmtpAjustes ValidarSmtp(JsonElement s)
    {
        if (s.ValueKind != JsonValueKind.Object)
        {
            throw new AvisoInvalidoException("missing smtp block");
        }
        var host = Texto(s, "host", 253);
        var seg = Texto(s, "security", 10).ToLowerInvariant();
        if (host.Length == 0 || host.Any(char.IsWhiteSpace))
        {
            throw new AvisoInvalidoException("enter the SMTP server");
        }
        if (seg is not ("ssl" or "starttls" or "none"))
        {
            throw new AvisoInvalidoException("invalid security (ssl, starttls or none)");
        }
        if (!s.TryGetProperty("port", out var p) || !p.TryGetInt32(out var puerto) || puerto is < 1 or > 65535)
        {
            throw new AvisoInvalidoException("invalid port (1-65535)");
        }
        var remitente = Remitente(Texto(s, "sender", 254));
        var user = Texto(s, "user", 254);
        var pass = s.TryGetProperty("password", out var pw) && pw.ValueKind == JsonValueKind.String ? pw.GetString() : null;
        if (user.Length > 0 && string.IsNullOrEmpty(pass))
        {
            throw new AvisoInvalidoException("enter the password (all SMTP fields must be sent again when editing)");
        }
        return new SmtpAjustes(host, puerto, seg, user, remitente, string.IsNullOrEmpty(pass) ? null : pass);
    }

    public void GuardarSmtp(SmtpAjustes nuevo)
    {
        lock (_lock)
        {
            _smtp = nuevo;
            Guardar();
        }
    }

    /// <summary>Borra la configuración SMTP (el monitor deja de poder enviar avisos hasta configurarla de nuevo).</summary>
    public void QuitarSmtp()
    {
        lock (_lock)
        {
            _smtp = null;
            Guardar();
        }
    }

    /// <summary>Destinatarios y casilla de «recuperación». Valida todo antes de aplicar; duplicados (sin distinguir mayúsculas) fusionados con OR.</summary>
    public (List<Destinatario> Altas, List<string> Bajas) GuardarDestinatarios(JsonElement cuerpo)
    {
        if (!cuerpo.TryGetProperty("recipients", out var r) || r.ValueKind != JsonValueKind.Array || r.GetArrayLength() > 100)
        {
            throw new AvisoInvalidoException("recipients must be a list of up to 100 entries");
        }
        // «notify_recovery» de nivel superior = valor por defecto de quien no traiga «recovery» (clientes anteriores).
        var porDefecto = cuerpo.TryGetProperty("notify_recovery", out var n) && n.ValueKind == JsonValueKind.True;
        var lista = new Dictionary<string, Destinatario>(StringComparer.OrdinalIgnoreCase);
        foreach (var x in r.EnumerateArray())
        {
            var email = Email(Texto(x, "email", 254), "email");
            var d = Bool(x, "downtime");
            var h = Bool(x, "high_usage");
            var rc = x.TryGetProperty("recovery", out var rv) ? Bool(x, "recovery") : porDefecto;
            lista[email] = lista.TryGetValue(email, out var previo) ? previo with { Downtime = previo.Downtime || d, HighUsage = previo.HighUsage || h, Recovery = previo.Recovery || rc } : new(email, d, h, rc);
        }
        lock (_lock)
        {
            var antes = _dest.Select(d => d.Email).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var altas = lista.Values.Where(d => !antes.Contains(d.Email)).ToList();
            var bajas = antes.Where(e => !lista.ContainsKey(e)).ToList();
            _dest = [.. lista.Values];
            Guardar();
            return (altas, bajas);
        }
    }

    private static bool Bool(JsonElement o, string clave) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(clave, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? v.GetBoolean() : throw new AvisoInvalidoException($"{clave} must be true or false");

    public static string Email(string e, string que)
    {
        try
        {
            var m = new MailAddress(e);
            if (m.Address == e && e.Length <= 254)
            {
                return e;
            }
        }
        catch (FormatException)
        {
            // cae al error de abajo
        }
        throw new AvisoInvalidoException($"invalid {que}: \"{e}\"");
    }

    /// <summary>Remitente: «correo» o «Nombre visible &lt;correo&gt;».</summary>
    private static string Remitente(string e)
    {
        if (MailboxAddress.TryParse(e, out var m) && m.Address.Contains('@', StringComparison.Ordinal))
        {
            return e;
        }
        throw new AvisoInvalidoException($"invalid sender: \"{e}\"");
    }

    private static string Texto(JsonElement o, string clave, int max)
    {
        var t = o.ValueKind == JsonValueKind.Object && o.TryGetProperty(clave, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";
        return t.Length > max ? throw new AvisoInvalidoException($"{clave} is too long") : t;
    }

    private void Cargar()
    {
        try
        {
            if (!File.Exists(_ruta) || JsonNode.Parse(File.ReadAllBytes(_ruta)) is not JsonObject r)
            {
                return;
            }
            var global = r["notify_recovery"]?.GetValue<bool>() ?? r["notify_restore"]?.GetValue<bool>() ?? false; // formato anterior: casilla global
            if (r["recipients"] is JsonArray rs)
            {
                _dest = [.. rs.Select(x => new Destinatario(x!["email"]!.GetValue<string>(), x["downtime"]!.GetValue<bool>(), x["high_usage"]!.GetValue<bool>(), x["recovery"]?.GetValue<bool>() ?? global))];
            }
            else if (r["groups"] is JsonArray gs)
            {
                // Formato antiguo con grupos (ADR 0008): emails únicos, solo caídas; el siguiente guardado ya escribe el formato nuevo.
                _dest = [.. gs.SelectMany(g => g!["emails"]!.AsArray().Select(e => e!.GetValue<string>()))
                    .Distinct(StringComparer.OrdinalIgnoreCase).Select(e => new Destinatario(e, true, false, global))];
            }
            if (r["smtp"] is JsonObject s)
            {
                string? pass = null;
                if (s["password_dpapi"]?.GetValue<string>() is { Length: > 0 } enc)
                {
                    try
                    {
                        pass = Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(enc), Entropia, DataProtectionScope.LocalMachine));
                    }
                    catch (Exception e) when (e is FormatException or CryptographicException)
                    {
                        pass = null; // copiado desde otro equipo: hay que volver a escribirla
                    }
                }
                _smtp = new SmtpAjustes(s["host"]!.GetValue<string>(), s["port"]!.GetValue<int>(), s["security"]!.GetValue<string>(),
                    s["user"]!.GetValue<string>(), s["from"]!.GetValue<string>(), pass);
            }
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException or NullReferenceException)
        {
            _smtp = null; // fichero ilegible: se parte de cero
            _dest = [];
        }
    }

    private void Guardar()
    {
        var raiz = new JsonObject
        {
            ["recipients"] = new JsonArray(_dest.Select(d => (JsonNode)new JsonObject { ["email"] = d.Email, ["downtime"] = d.Downtime, ["high_usage"] = d.HighUsage, ["recovery"] = d.Recovery }).ToArray()),
        };
        if (_smtp is { } s)
        {
            raiz["smtp"] = new JsonObject
            {
                ["host"] = s.Host, ["port"] = s.Port, ["security"] = s.Seguridad, ["user"] = s.Usuario, ["from"] = s.Remitente,
                ["password_dpapi"] = string.IsNullOrEmpty(s.Password) ? "" : Convert.ToBase64String(
                    ProtectedData.Protect(Encoding.UTF8.GetBytes(s.Password), Entropia, DataProtectionScope.LocalMachine)),
            };
        }
        var tmp = _ruta + ".tmp";
        File.WriteAllText(tmp, raiz.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, _ruta, true);
    }
}
