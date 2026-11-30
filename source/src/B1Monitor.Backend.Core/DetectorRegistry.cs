using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace B1Monitor.Backend.Core;

/// <summary>Un detector autorizado a empujar datos: su nombre y el SHA-256 de su token (el token en claro no se guarda).</summary>
public sealed record DetectorRegistrado(string Nombre, byte[] HashToken, string Origen);

/// <summary>
/// Registro de detectores autorizados (<c>POST /api/ingest</c>). Dos orígenes: la tabla <c>detectors</c> de la BD
/// (altas por código, ADR 0006; solo hash) y el <c>topology.json</c> heredado (tokens en claro, que aquí se convierten
/// a hash al leerlos y no se conservan). La resolución compara en tiempo constante contra TODAS las entradas.
/// </summary>
public sealed class DetectorRegistry
{
    public const string OrigenBd = "bd";
    public const string OrigenTopologia = "topology";

    private readonly string? _rutaTopologia;
    private readonly Func<IEnumerable<DetectorRegistrado>>? _origenBd;
    private readonly Action<string> _aviso;
    private readonly object _recarga = new();
    private volatile DetectorRegistrado[] _entradas = [];

    /// <param name="rutaTopologia"><c>topology.json</c> heredado (puede no existir).</param>
    /// <param name="origenBd">Lee la tabla <c>detectors</c> (B12); null si aún no hay tabla.</param>
    /// <param name="aviso">Recibe los avisos de lectura; nunca incluye valores de tokens.</param>
    public DetectorRegistry(string? rutaTopologia, Func<IEnumerable<DetectorRegistrado>>? origenBd = null,
        Action<string>? aviso = null)
    {
        _rutaTopologia = rutaTopologia;
        _origenBd = origenBd;
        _aviso = aviso ?? (_ => { });
        Recargar();
    }

    public static byte[] HashDeToken(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

    /// <summary>Vuelve a leer ambos orígenes. Si el JSON heredado está corrupto se conserva lo cargado de él antes.</summary>
    public void Recargar()
    {
        lock (_recarga) // una recarga lenta no puede publicar una lista vieja después de otra más reciente (revocaciones)
        {
            var lista = new List<DetectorRegistrado>();
            if (_origenBd is not null)
            {
                lista.AddRange(_origenBd());
            }
            lista.AddRange(LeerTopologia() ?? _entradas.Where(e => e.Origen == OrigenTopologia));
            _entradas = [.. lista];
        }
    }

    /// <summary>Bearer → nombre del detector, o null. Sin cortocircuito: recorre todas las entradas.</summary>
    public string? Resolver(string? bearer)
    {
        if (string.IsNullOrEmpty(bearer))
        {
            return null;
        }
        var hash = HashDeToken(bearer);
        string? nombre = null;
        foreach (var e in _entradas)
        {
            if (CryptographicOperations.FixedTimeEquals(e.HashToken, hash))
            {
                nombre = e.Nombre; // con un token repetido gana la última entrada, como el dict de Python
            }
        }
        return nombre;
    }

    /// <summary>De dónde sale el alta del detector: <c>bd</c> (tabla de altas) o <c>topology</c> (fichero heredado); null si no existe.</summary>
    public string? Origen(string nombre) => _entradas.FirstOrDefault(e => e.Nombre == nombre)?.Origen;

    public IReadOnlyList<string> Nombres() => _entradas.Select(e => e.Nombre).Distinct().Order(StringComparer.Ordinal).ToList();

    private List<DetectorRegistrado>? LeerTopologia()
    {
        if (_rutaTopologia is null || !File.Exists(_rutaTopologia))
        {
            return [];
        }
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(File.ReadAllBytes(_rutaTopologia));
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            _aviso($"detectors: could not read {_rutaTopologia}: {e.GetType().Name}");
            return null;
        }
        using (doc)
        {
            var res = new List<DetectorRegistrado>();
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return res;
            }
            foreach (var entrada in doc.RootElement.EnumerateArray())
            {
                var nombre = Texto(entrada, "name");
                var token = Texto(entrada, "token");
                if (string.IsNullOrEmpty(nombre) || string.IsNullOrEmpty(token))
                {
                    var claves = entrada.ValueKind == JsonValueKind.Object
                        ? string.Join(", ", entrada.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal))
                        : entrada.ValueKind.ToString();
                    _aviso($"detectors: invalid entry in {_rutaTopologia} (name/token missing); keys present: {claves}");
                    continue;
                }
                res.Add(new DetectorRegistrado(nombre, HashDeToken(token), OrigenTopologia));
            }
            return res;
        }
    }

    private static string? Texto(JsonElement objeto, string clave) =>
        objeto.ValueKind == JsonValueKind.Object && objeto.TryGetProperty(clave, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;
}
