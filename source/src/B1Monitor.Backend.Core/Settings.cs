using System.Globalization;
using System.Text;
using System.Text.Json;

namespace B1Monitor.Backend.Core;

/// <summary>Un valor de ajuste no es válido (el mensaje va tal cual al HTTP 400).</summary>
public sealed class AjusteInvalidoException(string mensaje) : ArgumentException(mensaje);

/// <summary>
/// Ajustes en caliente del backend (<c>runtime_settings.json</c>): retención del histórico y cadencia de purga.
/// Mismas claves, límites y mensajes que <c>settings.py</c>. <c>retention_seconds = 0</c> se rechaza y un fichero antiguo
/// con 0 se migra al defecto al cargarlo. <c>poll_interval_seconds</c> es heredado y no tiene efecto.
/// </summary>
public sealed class Settings
{
    public const int RetencionDefecto = 2592000; // 30 d (ADR 0005)
    public const int RetencionMinima = 60;
    public const int RetencionMaxima = 31536000; // 365 d
    public const long MaxDbMbDefecto = 1024;

    public const double PushDefecto = 1.5;
    public const double PushMinimo = 1;
    public const double PushMaximo = 3600;

    private static readonly string[] Claves =
        ["poll_interval_seconds", "push_interval_seconds", "retention_seconds", "purge_interval_seconds", "max_db_mb", "detector_aliases", "central_server_name"];

    private readonly object _lock = new();
    private readonly string _ruta;
    private double _poll = 10;
    private bool _pollEntero = true;
    private double _push = PushDefecto;
    private long _retencion = RetencionDefecto;
    private long _purga = 60;
    private long _maxDbMb = MaxDbMbDefecto;
    private Dictionary<string, string> _alias = [];
    private string _titulo = ""; // vacío = título por defecto de la UI; solo se serializa si tiene valor

    public Settings(string ruta)
    {
        _ruta = ruta;
        Cargar();
    }

    /// <summary>Texto de la migración aplicada al cargar (p. ej. «retention_seconds 0 -> 604800») o null.</summary>
    public string? Migrado { get; private set; }

    /// <summary>Cada cuántos segundos empujan los detectores al backend (se lo dice el backend en la respuesta de <c>/api/ingest</c>).</summary>
    public double PushIntervalSeconds { get { lock (_lock) { return _push; } } }

    public long RetentionSeconds { get { lock (_lock) { return _retencion; } } }

    public long PurgeIntervalSeconds { get { lock (_lock) { return _purga; } } }

    public long MaxDbMb { get { lock (_lock) { return _maxDbMb; } } }

    public const string TituloDefecto = "B1 Web Client Monitor - ENV";

    /// <summary>Nombre del servidor central que ven la UI y los correos.</summary>
    public string CentralServerName { get { lock (_lock) { return _titulo.Length > 0 ? _titulo : TituloDefecto; } } }

    public IReadOnlyDictionary<string, string> DetectorAliases
    {
        get { lock (_lock) { return new Dictionary<string, string>(_alias); } }
    }

    /// <summary>JSON del estado actual (lo que devuelve <c>GET /api/settings</c>), con las claves en el orden de Python.</summary>
    public byte[] ComoJson()
    {
        lock (_lock)
        {
            return Serializar(false);
        }
    }

    /// <summary>Estado actual como diccionario ordenado (poll, retención, purga, tope de BD, alias), para componer vistas.</summary>
    public Dictionary<string, object?> ComoDiccionario()
    {
        lock (_lock)
        {
            var d = new Dictionary<string, object?>
            {
                ["poll_interval_seconds"] = _pollEntero ? (object)(long)_poll : _poll,
                ["push_interval_seconds"] = _push,
                ["retention_seconds"] = _retencion,
                ["purge_interval_seconds"] = _purga,
                ["max_db_mb"] = _maxDbMb,
                ["detector_aliases"] = _alias.ToDictionary(kv => kv.Key, kv => (object?)kv.Value),
            };
            if (_titulo.Length > 0)
            {
                d["central_server_name"] = _titulo;
            }
            return d;
        }
    }

    /// <summary>
    /// Valida TODAS las claves conocidas antes de aplicar ninguna; devuelve el JSON del estado final.
    /// Lanza <see cref="AjusteInvalidoException"/> si algún valor no es válido (no se aplica nada).
    /// </summary>
    public byte[] Actualizar(JsonElement parcial)
    {
        if (parcial.ValueKind != JsonValueKind.Object)
        {
            throw new AjusteInvalidoException("expected a JSON object");
        }
        var limpio = new List<(string Clave, object Valor)>();
        try
        {
            foreach (var p in parcial.EnumerateObject())
            {
                if (Array.IndexOf(Claves, p.Name) >= 0)
                {
                    limpio.Add((p.Name, Validar(p.Name, p.Value)));
                }
            }
        }
        catch (InvalidOperationException) // texto con UTF-8 inválido: no se puede leer como cadena
        {
            throw new AjusteInvalidoException("invalid JSON");
        }
        lock (_lock)
        {
            foreach (var (clave, valor) in limpio)
            {
                Aplicar(clave, valor);
            }
            GuardarBloqueado();
            return Serializar(false);
        }
    }

    private void Cargar()
    {
        if (!File.Exists(_ruta))
        {
            return;
        }
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(File.ReadAllBytes(_ruta));
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            return; // fichero corrupto: se queda en los defectos
        }
        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return;
            }
            var datos = doc.RootElement;
            var cero = !EsVerdadero(datos, "retention_seconds");
            lock (_lock)
            {
                foreach (var p in datos.EnumerateObject())
                {
                    if (Array.IndexOf(Claves, p.Name) < 0 || (p.Name == "retention_seconds" && cero))
                    {
                        continue;
                    }
                    try
                    {
                        Aplicar(p.Name, Validar(p.Name, p.Value));
                    }
                    catch (AjusteInvalidoException)
                    {
                        // valor inválido en el fichero: se queda el defecto
                    }
                }
                if (cero)
                {
                    // Modelo antiguo: retención 0 = purgar todo cada purge_interval. Se migra a los defectos nuevos.
                    _retencion = RetencionDefecto;
                    if (_purga == 300)
                    {
                        _purga = 60;
                    }
                    Migrado = $"retention_seconds 0 -> {RetencionDefecto}";
                    GuardarBloqueado();
                }
            }
        }
    }

    /// <summary>Equivale a <c>bool(data.get(k))</c> de Python para el valor JSON de la clave.</summary>
    private static bool EsVerdadero(JsonElement objeto, string clave)
    {
        if (!objeto.TryGetProperty(clave, out var v))
        {
            return false;
        }
        return v.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.Number => v.GetDouble() != 0,
            JsonValueKind.String => v.GetString()!.Length > 0,
            JsonValueKind.Array => v.GetArrayLength() > 0,
            JsonValueKind.Object => v.EnumerateObject().Any(),
            _ => false,
        };
    }

    private static object Validar(string clave, JsonElement v)
    {
        if (clave == "central_server_name")
        {
            return v.ValueKind == JsonValueKind.String
                ? Recortar(string.Concat(v.GetString()!.Where(c => !char.IsControl(c))).Trim(), 60) // va en el asunto de los correos
                : throw new AjusteInvalidoException("central_server_name must be a string");
        }
        if (clave == "detector_aliases")
        {
            if (v.ValueKind != JsonValueKind.Object)
            {
                throw new AjusteInvalidoException("detector_aliases must be an object {detector: alias}");
            }
            var res = new Dictionary<string, string>();
            foreach (var p in v.EnumerateObject())
            {
                var alias = TextoPython(p.Value).Trim();
                if (alias.Length > 0)
                {
                    res[Recortar(p.Name, 80)] = Recortar(alias, 60);
                }
            }
            return res;
        }
        var f = ComoNumero(v) ?? throw new AjusteInvalidoException($"{clave} must be numeric");
        if (double.IsNaN(f) || double.IsInfinity(f))
        {
            throw new AjusteInvalidoException($"{clave} is not a finite number");
        }
        switch (clave)
        {
            case "retention_seconds":
                if (f <= 0)
                {
                    throw new AjusteInvalidoException(
                        "retention_seconds must be > 0 (0 no longer means 'purge everything': use POST /api/history/clear)");
                }
                if (f < RetencionMinima || f > RetencionMaxima)
                {
                    throw new AjusteInvalidoException($"retention_seconds must be between {RetencionMinima} and {RetencionMaxima}");
                }
                return (long)f;
            case "purge_interval_seconds":
                return Math.Max(5L, Truncar(f));
            case "poll_interval_seconds":
                return Math.Max(1.0, f);
            case "push_interval_seconds":
                if (f < PushMinimo || f > PushMaximo)
                {
                    throw new AjusteInvalidoException($"push_interval_seconds must be between {PushMinimo} and {PushMaximo}");
                }
                return f;
            default: // max_db_mb
                return Math.Max(0L, Truncar(f));
        }
    }

    private static long Truncar(double f) => f >= long.MaxValue ? long.MaxValue : f <= long.MinValue ? long.MinValue : (long)f;

    /// <summary>Recorte por puntos de código (como el slicing de str de Python).</summary>
    private static string Recortar(string s, int max)
    {
        var sb = new StringBuilder();
        var n = 0;
        foreach (var r in s.EnumerateRunes())
        {
            if (n++ == max)
            {
                break;
            }
            sb.Append(r.ToString());
        }
        return sb.ToString();
    }

    /// <summary>Equivale a <c>str(valor)</c> para los valores JSON que puede traer un alias.</summary>
    private static string TextoPython(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.String => v.GetString()!,
        JsonValueKind.True => "True",
        JsonValueKind.False => "False",
        JsonValueKind.Null => "None",
        _ => v.GetRawText(),
    };

    /// <summary>Equivale a <c>float(v)</c> de Python: número, booleano o texto numérico; el resto no es numérico (null).</summary>
    private static double? ComoNumero(JsonElement v)
    {
        switch (v.ValueKind)
        {
            case JsonValueKind.Number:
                return v.GetDouble();
            case JsonValueKind.True:
                return 1;
            case JsonValueKind.False:
                return 0;
            case JsonValueKind.String:
                var t = v.GetString()!.Trim().Replace("_", "", StringComparison.Ordinal);
                var minus = t.ToLowerInvariant();
                if (minus is "inf" or "+inf" or "infinity" or "+infinity")
                {
                    return double.PositiveInfinity;
                }
                if (minus is "-inf" or "-infinity")
                {
                    return double.NegativeInfinity;
                }
                if (minus is "nan" or "+nan" or "-nan")
                {
                    return double.NaN;
                }
                return double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;
            default:
                return null;
        }
    }

    private void Aplicar(string clave, object valor)
    {
        switch (clave)
        {
            case "retention_seconds":
                _retencion = (long)valor;
                break;
            case "purge_interval_seconds":
                _purga = (long)valor;
                break;
            case "max_db_mb":
                _maxDbMb = (long)valor;
                break;
            case "poll_interval_seconds":
                _poll = (double)valor;
                _pollEntero = false;
                break;
            case "push_interval_seconds":
                _push = (double)valor;
                break;
            case "central_server_name":
                _titulo = (string)valor;
                break;
            default:
                _alias = (Dictionary<string, string>)valor;
                break;
        }
    }

    private byte[] Serializar(bool indentado)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions
        {
            Indented = indentado,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }))
        {
            w.WriteStartObject();
            w.WritePropertyName("poll_interval_seconds");
            if (_pollEntero)
            {
                w.WriteNumberValue((long)_poll);
            }
            else
            {
                w.WriteRawValue(_poll == Math.Floor(_poll) && Math.Abs(_poll) < 1e15
                    ? _poll.ToString("0.0", CultureInfo.InvariantCulture)
                    : _poll.ToString("R", CultureInfo.InvariantCulture));
            }
            w.WriteNumber("push_interval_seconds", _push);
            w.WriteNumber("retention_seconds", _retencion);
            w.WriteNumber("purge_interval_seconds", _purga);
            w.WriteNumber("max_db_mb", _maxDbMb);
            w.WriteStartObject("detector_aliases");
            foreach (var (k, a) in _alias)
            {
                w.WriteString(k, a);
            }
            w.WriteEndObject();
            if (_titulo.Length > 0)
            {
                w.WriteString("central_server_name", _titulo);
            }
            w.WriteEndObject();
        }
        return ms.ToArray();
    }

    private void GuardarBloqueado()
    {
        try
        {
            var tmp = _ruta + ".tmp";
            File.WriteAllBytes(tmp, Serializar(true));
            File.Move(tmp, _ruta, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // persistencia best-effort; los valores en memoria siguen siendo válidos
        }
    }
}
