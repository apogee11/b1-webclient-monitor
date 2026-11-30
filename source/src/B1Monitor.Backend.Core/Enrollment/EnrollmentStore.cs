using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace B1Monitor.Backend.Core.Enrollment;

/// <summary>Código de alta recién creado. El texto en claro solo existe aquí: la BD guarda únicamente su hash.</summary>
public sealed record CodigoCreado(string Codigo, double ExpiraEn, string? Etiqueta);

public enum ResultadoCanje
{
    Correcto,

    /// <summary>No existe, caducó o ya se usó (no se distingue).</summary>
    CodigoInvalido,

    NombreEnUso,
}

public sealed record CanjeAlta(ResultadoCanje Resultado, string? Nombre = null, string? Token = null);

/// <summary>Fila de la tabla <c>detectors</c> sin el hash del token.</summary>
public sealed record DetectorAlta(string Nombre, double AltaEn, string? Version);

/// <summary>
/// Altas de detectores (ADR 0006): tablas <c>enroll_codes</c>, <c>detectors</c> y <c>audit</c> en la misma SQLite del
/// backend (aditivas: no tocan el esquema v2 ni las tablas que borra «limpiar historial»). Solo se guardan hashes SHA-256
/// del código (con sal del servidor) y del token; la auditoría nunca lleva el código ni el token.
/// </summary>
public sealed class EnrollmentStore : IDisposable
{
    public const string Alfabeto = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    public static readonly TimeSpan TtlMinimo = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan TtlMaximo = TimeSpan.FromDays(7);
    public static readonly TimeSpan TtlDefecto = TimeSpan.FromHours(24);

    private readonly SqliteConnection _db;
    private readonly object _lock = new();
    private readonly Func<double> _reloj;
    private readonly string _sal;
    private long _auditadas;

    public EnrollmentStore(string ruta, Func<double>? reloj = null)
    {
        _reloj = reloj ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0);
        _db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = ruta, Pooling = false }.ToString());
        _db.Open();
        Ejecutar("PRAGMA busy_timeout=30000");
        if (Escalar("SELECT COUNT(*) FROM sqlite_master") is 0L)
        {
            Ejecutar("PRAGMA auto_vacuum=INCREMENTAL"); // BD nueva: igual que el EventStore (si el alta la crea antes)
        }
        Ejecutar("PRAGMA journal_mode=WAL");
        Ejecutar("PRAGMA synchronous=NORMAL");
        Ejecutar("CREATE TABLE IF NOT EXISTS enroll_meta(k TEXT PRIMARY KEY, v TEXT)");
        Ejecutar("CREATE TABLE IF NOT EXISTS enroll_codes(id INTEGER PRIMARY KEY, hash TEXT UNIQUE NOT NULL, created_at REAL, " +
                 "expires_at REAL, used_at REAL, label TEXT, created_by TEXT, replace_existing INT NOT NULL DEFAULT 0)");
        if (Escalar("SELECT COUNT(*) FROM pragma_table_info('enroll_codes') WHERE name='permanent'") is 0L)
        {
            Ejecutar("ALTER TABLE enroll_codes ADD COLUMN permanent INT NOT NULL DEFAULT 0");
        }
        Ejecutar("CREATE TABLE IF NOT EXISTS detectors(name TEXT PRIMARY KEY, token_hash TEXT NOT NULL, created_at REAL, version TEXT)");
        Ejecutar("CREATE TABLE IF NOT EXISTS audit(id INTEGER PRIMARY KEY, ts REAL, event TEXT, detector TEXT, ip TEXT, detail TEXT)");
        _sal = Escalar("SELECT v FROM enroll_meta WHERE k='salt'") as string ?? NuevaSal();
    }

    private string NuevaSal()
    {
        var sal = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        Ejecutar("INSERT OR IGNORE INTO enroll_meta(k,v) VALUES('salt',$v)", ("$v", sal));
        return (string)Escalar("SELECT v FROM enroll_meta WHERE k='salt'")!;
    }

    // ------------------------------------------------------------------ códigos
    /// <summary>Crea un código <c>XXXX-XXXX-XXXX</c> (60 bits de un CSPRNG, Crockford base32) y guarda solo su hash.</summary>
    public CodigoCreado CrearCodigo(TimeSpan? ttl = null, string? etiqueta = null, string creadoPor = "cli", bool reemplazar = false)
    {
        var vida = ttl ?? TtlDefecto;
        if (vida < TtlMinimo || vida > TtlMaximo)
        {
            throw new ArgumentOutOfRangeException(nameof(ttl), "The expiry must be between 10 minutes and 7 days.");
        }
        var bytes = RandomNumberGenerator.GetBytes(8);
        var valor = BitConverter.ToUInt64(bytes) >> 4; // 60 bits
        var sb = new StringBuilder(14);
        for (var i = 11; i >= 0; i--)
        {
            sb.Append(Alfabeto[(int)((valor >> (5 * i)) & 31)]);
            if (i is 8 or 4)
            {
                sb.Append('-');
            }
        }
        var codigo = sb.ToString();
        var ahora = _reloj();
        var expira = ahora + vida.TotalSeconds;
        lock (_lock)
        {
            Ejecutar("INSERT INTO enroll_codes(hash,created_at,expires_at,label,created_by,replace_existing) VALUES($h,$c,$e,$l,$b,$r)",
                ("$h", Hash(codigo)), ("$c", ahora), ("$e", expira), ("$l", etiqueta), ("$b", creadoPor), ("$r", reemplazar ? 1 : 0));
            Auditar("codigo_creado", null, null, $"caduca={expira.ToString("F0", CultureInfo.InvariantCulture)} etiqueta={etiqueta}");
        }
        return new CodigoCreado(codigo, expira, etiqueta);
    }

    /// <summary>Caducidad que se anota a un código permanente (año 9999).</summary>
    public const double SinCaducidad = 253402300799;

    /// <summary>
    /// Registra la clave de alta COMPARTIDA del despliegue (UAT): un código fijo, reutilizable y sin caducidad. Sustituye a
    /// cualquier otra clave permanente anterior (solo hay una a la vez) y no toca los códigos de un solo uso. Al canjearla se
    /// rota el token del detector que ya exista con ese nombre (reinstalar no exige revocar nada). Devuelve false si el formato
    /// no es válido (12 caracteres del alfabeto XXXX-XXXX-XXXX). Idempotente.
    /// </summary>
    public bool AsegurarClavePermanente(string? codigo, string creadoPor = "cli")
    {
        var n = Normalizar(codigo);
        if (n is null)
        {
            return false;
        }
        lock (_lock)
        {
            var hash = Hash(n);
            if (Escalar("SELECT 1 FROM enroll_codes WHERE hash=$h AND permanent=1", ("$h", hash)) is not null)
            {
                return true;
            }
            Ejecutar("DELETE FROM enroll_codes WHERE permanent=1");
            Ejecutar("INSERT OR REPLACE INTO enroll_codes(hash,created_at,expires_at,label,created_by,replace_existing,permanent) VALUES($h,$c,$e,'clave compartida',$b,1,1)",
                ("$h", hash), ("$c", _reloj()), ("$e", SinCaducidad), ("$b", creadoPor));
            Auditar("clave_permanente", null, null, "clave compartida registrada o cambiada");
        }
        return true;
    }

    /// <summary>Normaliza lo que escribe una persona (mayúsculas, sin guiones ni espacios, I/L -> 1, O -> 0); null si no son 12 caracteres válidos.</summary>
    public static string? Normalizar(string? texto)
    {
        if (string.IsNullOrWhiteSpace(texto))
        {
            return null;
        }
        var limpio = new StringBuilder();
        foreach (var c in texto.ToUpperInvariant())
        {
            if (c is '-' or ' ')
            {
                continue;
            }
            limpio.Append(c switch { 'I' or 'L' => '1', 'O' => '0', _ => c });
        }
        var s = limpio.ToString();
        return s.Length == 12 && s.All(c => Alfabeto.Contains(c)) ? $"{s[..4]}-{s[4..8]}-{s[8..]}" : null;
    }

    private string Hash(string codigoNormalizado) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_sal + codigoNormalizado))).ToLowerInvariant();

    /// <summary>¿Existe, no ha caducado y no se ha usado? No lo consume.</summary>
    public bool CodigoValido(string? codigo)
    {
        var n = Normalizar(codigo);
        if (n is null)
        {
            return false;
        }
        lock (_lock)
        {
            return Escalar("SELECT 1 FROM enroll_codes WHERE hash=$h AND used_at IS NULL AND expires_at>$n", ("$h", Hash(n)), ("$n", _reloj())) is not null;
        }
    }

    /// <summary>
    /// Canjea el código: crea (o rota, si el código se emitió con «reemplazar») el detector y quema el código en una
    /// sola transacción. Un nombre ya existente no quema el código.
    /// </summary>
    public CanjeAlta Canjear(string? codigo, string nombre, string? version, string? ip)
    {
        var n = Normalizar(codigo);
        lock (_lock)
        {
            Ejecutar("BEGIN IMMEDIATE");
            try
            {
                var ahora = _reloj();
                long? id = null;
                var reemplazar = false;
                var permanente = false;
                if (n is not null)
                {
                    using var cmd = Comando("SELECT id, replace_existing, permanent FROM enroll_codes WHERE hash=$h AND used_at IS NULL AND expires_at>$n",
                        ("$h", Hash(n)), ("$n", ahora));
                    using var r = cmd.ExecuteReader();
                    if (r.Read())
                    {
                        id = r.GetInt64(0);
                        reemplazar = r.GetInt64(1) != 0;
                        permanente = r.GetInt64(2) != 0;
                    }
                }
                if (id is null)
                {
                    Ejecutar("ROLLBACK");
                    Auditar("alta_rechazada", null, ip, "codigo invalido");
                    return new CanjeAlta(ResultadoCanje.CodigoInvalido);
                }
                var existe = Escalar("SELECT 1 FROM detectors WHERE name=$n", ("$n", nombre)) is not null;
                if (existe && !reemplazar)
                {
                    Ejecutar("ROLLBACK");
                    Auditar("alta_rechazada", nombre, ip, "nombre en uso");
                    return new CanjeAlta(ResultadoCanje.NombreEnUso);
                }
                var token = Base64Url(RandomNumberGenerator.GetBytes(32));
                var hashToken = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();
                Ejecutar("INSERT INTO detectors(name,token_hash,created_at,version) VALUES($n,$t,$c,$v) " +
                         "ON CONFLICT(name) DO UPDATE SET token_hash=excluded.token_hash, created_at=excluded.created_at, version=excluded.version",
                    ("$n", nombre), ("$t", hashToken), ("$c", ahora), ("$v", version));
                if (!permanente)
                {
                    Ejecutar("UPDATE enroll_codes SET used_at=$u WHERE id=$i", ("$u", ahora), ("$i", id.Value));
                }
                Auditar(existe ? "token_rotado" : "alta", nombre, ip, $"version={version}");
                Ejecutar("COMMIT");
                return new CanjeAlta(ResultadoCanje.Correcto, nombre, token);
            }
            catch
            {
                try
                {
                    Ejecutar("ROLLBACK");
                }
                catch (SqliteException)
                {
                    // la transacción ya estaba cerrada
                }
                throw;
            }
        }
    }

    // ------------------------------------------------------------------ detectores
    /// <summary>Detectores dados de alta con su hash de token, para <c>DetectorRegistry</c>.</summary>
    public IEnumerable<DetectorRegistrado> Registrados()
    {
        lock (_lock)
        {
            using var cmd = Comando("SELECT name, token_hash FROM detectors");
            using var r = cmd.ExecuteReader();
            var lista = new List<DetectorRegistrado>();
            while (r.Read())
            {
                lista.Add(new DetectorRegistrado(r.GetString(0), Convert.FromHexString(r.GetString(1)), DetectorRegistry.OrigenBd));
            }
            return lista;
        }
    }

    public List<DetectorAlta> Detectores()
    {
        lock (_lock)
        {
            using var cmd = Comando("SELECT name, created_at, version FROM detectors ORDER BY name");
            using var r = cmd.ExecuteReader();
            var lista = new List<DetectorAlta>();
            while (r.Read())
            {
                lista.Add(new DetectorAlta(r.GetString(0), r.GetDouble(1), r.IsDBNull(2) ? null : r.GetString(2)));
            }
            return lista;
        }
    }

    /// <summary>Revoca el alta de un detector (su token deja de valer). False si no existía en la tabla.</summary>
    public bool Revocar(string nombre, string? ip)
    {
        lock (_lock)
        {
            var n = Ejecutar("DELETE FROM detectors WHERE name=$n", ("$n", nombre));
            Auditar(n > 0 ? "revocado" : "revocacion_sin_efecto", nombre, ip, null);
            return n > 0;
        }
    }

    public const int AuditoriaMaxFilas = 10_000;

    public void Auditar(string evento, string? detector, string? ip, string? detalle)
    {
        lock (_lock)
        {
            Ejecutar("INSERT INTO audit(ts,event,detector,ip,detail) VALUES($t,$e,$d,$i,$x)",
                ("$t", _reloj()), ("$e", evento), ("$d", detector), ("$i", ip), ("$x", detalle));
            if (++_auditadas % 200 == 0) // la tabla no crece sin límite
            {
                Ejecutar("DELETE FROM audit WHERE id <= (SELECT MAX(id) FROM audit) - $m", ("$m", AuditoriaMaxFilas));
            }
        }
    }

    /// <summary>Entradas de auditoría más recientes primero (para pruebas y diagnóstico).</summary>
    public List<(double Ts, string Evento, string? Detector, string? Ip, string? Detalle)> UltimaAuditoria(int limite = 100)
    {
        lock (_lock)
        {
            using var cmd = Comando("SELECT ts,event,detector,ip,detail FROM audit ORDER BY id DESC LIMIT $l", ("$l", limite));
            using var r = cmd.ExecuteReader();
            var lista = new List<(double, string, string?, string?, string?)>();
            while (r.Read())
            {
                lista.Add((r.GetDouble(0), r.GetString(1), Nulo(r, 2), Nulo(r, 3), Nulo(r, 4)));
            }
            return lista;
        }
    }

    private static string? Nulo(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    private static string Base64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private SqliteCommand Comando(string sql, params (string, object?)[] ps)
    {
        var cmd = _db.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (k, v) in ps)
        {
            cmd.Parameters.AddWithValue(k, v ?? DBNull.Value);
        }
        return cmd;
    }

    private int Ejecutar(string sql, params (string, object?)[] ps)
    {
        using var cmd = Comando(sql, ps);
        return cmd.ExecuteNonQuery();
    }

    private object? Escalar(string sql, params (string, object?)[] ps)
    {
        using var cmd = Comando(sql, ps);
        return cmd.ExecuteScalar();
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _db.Dispose();
        }
    }
}
