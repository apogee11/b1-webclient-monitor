using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace B1Monitor.Backend.Core.Store;

/// <summary>Resultado de abrir un almacén cuya BD tenía el esquema legado: de dónde venía y cuántas filas se migraron.</summary>
public sealed record MigracionInfo(string Origen, int Filas, string Copia);

/// <summary>
/// Almacén durable central (SQLite) del backend. Esquema v2 idéntico al de <c>eventstore.py</c>: una BD creada por el
/// backend Python se abre tal cual y viceversa. Escrituras: una sola conexión bajo <see cref="WLock"/>; lecturas: pool de
/// conexiones de solo lectura (WAL), que nunca bloquean la ingesta. Esta parte lleva el ciclo de vida (apertura,
/// mantenimiento del WAL, pool de lectores); el resto de la clase está repartido en <c>EventStore.*.cs</c>.
/// </summary>
public sealed partial class EventStore : IDisposable
{
    private const int MaxLectoresEnPool = 8;
    private const int ProgresoCadaInstrucciones = 20000;

    private readonly ConcurrentStack<SqliteConnection> _pool = new();
    private readonly ManualResetEventSlim _paraMantenimiento = new(false);
    private readonly Thread _mantenimiento;
    private double _retention;
    private long _walBacklog;
    private int _cerrado;

    /// <summary>Reloj inyectable (epoch en segundos): sustituye a <c>time.time()</c> en todo el almacén.</summary>
    internal Func<double> Reloj { get; }

    /// <summary>Ruta del fichero SQLite.</summary>
    public string Ruta { get; }

    private int _maxDbMb;

    /// <summary>Tope de tamaño de la BD en MB (0 = sin tope). Se puede cambiar en caliente (ajustes del backend).</summary>
    public int MaxDbMb
    {
        get => Volatile.Read(ref _maxDbMb);
        set => Volatile.Write(ref _maxDbMb, value);
    }

    internal int MaxScanRows { get; }

    /// <summary>Conexión de escritura (única). Toda escritura se hace con <see cref="WLock"/> tomado.</summary>
    internal SqliteConnection Db { get; }

    /// <summary>Serializa las escrituras (reentrante, como el <c>RLock</c> de Python).</summary>
    internal object WLock { get; } = new();

    /// <summary>Bytes del WAL pendientes de copiar al fichero principal (los publica el mantenimiento).</summary>
    internal long WalBacklog
    {
        get => Interlocked.Read(ref _walBacklog);
        set => Interlocked.Exchange(ref _walBacklog, value);
    }

    /// <summary>No nulo si al abrir se migró un esquema legado.</summary>
    public MigracionInfo? Migrado { get; private set; }

    /// <param name="ruta">Fichero SQLite (se crea con su carpeta si no existe).</param>
    /// <param name="retentionSeconds">Retención; 0 equivale al defecto (7 días), como en Python.</param>
    /// <param name="maxDbMb">Tope de tamaño en MB (0 = sin tope).</param>
    /// <param name="maxScanRows">Máximo de filas que recorre una búsqueda por texto.</param>
    /// <param name="reloj">Reloj en segundos epoch; por defecto el del sistema.</param>
    public EventStore(string ruta, double retentionSeconds = 604800, int maxDbMb = AlmacenConstantes.MaxDbMbDefecto,
        int maxScanRows = AlmacenConstantes.MaxScanRows, Func<double>? reloj = null)
    {
        Ruta = ruta;
        Reloj = reloj ?? RelojSistema;
        _retention = retentionSeconds != 0 ? retentionSeconds : Settings.RetencionDefecto;
        MaxDbMb = maxDbMb;
        MaxScanRows = maxScanRows;
        var carpeta = Path.GetDirectoryName(Path.GetFullPath(ruta));
        if (!string.IsNullOrEmpty(carpeta))
        {
            Directory.CreateDirectory(carpeta);
        }
        Db = Abrir(ruta, SqliteOpenMode.ReadWriteCreate);
        try
        {
            Ejecutar(Db, "PRAGMA busy_timeout=30000");
            var hayEvents = Filas(Db, "SELECT 1 FROM sqlite_master WHERE type='table' AND name='events'").Count > 0;
            if (!hayEvents)
            {
                Ejecutar(Db, "PRAGMA auto_vacuum=INCREMENTAL");
            }
            Filas(Db, "PRAGMA journal_mode=WAL");
            Ejecutar(Db, "PRAGMA synchronous=NORMAL");
            Ejecutar(Db, "PRAGMA temp_store=MEMORY");
            Ejecutar(Db, "PRAGMA cache_size=-40000");
            // Sin checkpoint automático dentro del commit (con índices de claves aleatorias cada lote ensucia ~1000
            // páginas y los commits se paraban segundos): lo hace un hilo aparte (ver BucleMantenimiento).
            Ejecutar(Db, "PRAGMA wal_autocheckpoint=0");
            Ejecutar(Db, "PRAGMA journal_size_limit=67108864");
            if (hayEvents)
            {
                var cols = Filas(Db, "PRAGMA table_info(events)").Select(r => (string)r[1]!).ToHashSet(StringComparer.Ordinal);
                if (!cols.Contains("cls"))
                {
                    MigrarLegado();
                }
            }
            CrearEsquema();
        }
        catch
        {
            Db.Dispose();
            throw;
        }
        _mantenimiento = new Thread(BucleMantenimiento) { Name = "store-maint", IsBackground = true };
        _mantenimiento.Start();
    }

    private static double RelojSistema() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    /// <summary>Retención actual en segundos.</summary>
    public double Retention => Volatile.Read(ref _retention);

    public void SetRetention(double seconds) => Volatile.Write(ref _retention, seconds);

    private readonly object _pushLock = new();
    private double _pushS = 1.5, _pushPrevS, _pushPrevHasta;

    /// <summary>
    /// Cadencia con la que empujan los detectores. Al BAJARLA, los detectores siguen esperando el valor viejo hasta su
    /// próximo envío: se conserva el anterior un periodo para no marcarlos como caídos/«sin datos» durante la transición.
    /// </summary>
    public void SetPushInterval(double seconds)
    {
        lock (_pushLock)
        {
            if (seconds < _pushS)
            {
                _pushPrevS = _pushS;
                _pushPrevHasta = Reloj() + _pushS * 1.5;
            }
            _pushS = seconds;
        }
    }

    /// <summary>Intervalo de empuje que se debe esperar ahora mismo (el nuevo, o el viejo durante la transición).</summary>
    public double PushIntervalEfectivo
    {
        get
        {
            lock (_pushLock)
            {
                return Reloj() < _pushPrevHasta ? Math.Max(_pushS, _pushPrevS) : _pushS;
            }
        }
    }

    /// <summary>Silencio (s) a partir del cual un detector está «sin datos» / caído: 30 s o 3 envíos, lo que sea mayor.</summary>
    public double SilencioMaximoS => Math.Max(30.0, 3 * PushIntervalEfectivo);

    /// <summary>Instante por debajo del cual las lecturas ya no ven nada (el borrado físico va detrás).</summary>
    public double RetentionFloor(double? now = null) => (now is { } n && n != 0 ? n : Reloj()) - Retention;

    // ------------------------------------------------------------------ SQL auxiliar

    internal static SqliteConnection Abrir(string ruta, SqliteOpenMode modo)
    {
        var cs = new SqliteConnectionStringBuilder { DataSource = ruta, Mode = modo, Pooling = false, DefaultTimeout = 30 };
        var c = new SqliteConnection(cs.ConnectionString);
        c.Open();
        return c;
    }

    /// <summary>
    /// Crea un comando con el SQL del Python tal cual: cada <c>?</c> se enlaza, por orden, con <paramref name="args"/>
    /// (el SQL no puede llevar un <c>?</c> literal). <c>null</c> se enlaza como NULL.
    /// </summary>
    internal static SqliteCommand Comando(SqliteConnection db, string sql, params object?[] args)
    {
        var cmd = db.CreateCommand();
        var sb = new StringBuilder(sql.Length + 8);
        var i = 0;
        foreach (var ch in sql)
        {
            if (ch == '?')
            {
                var nombre = "$p" + i.ToString(CultureInfo.InvariantCulture);
                sb.Append(nombre);
                cmd.Parameters.AddWithValue(nombre, args[i] ?? DBNull.Value);
                i++;
            }
            else
            {
                sb.Append(ch);
            }
        }
        if (i != args.Length)
        {
            throw new ArgumentException("El número de '?' no coincide con los argumentos.");
        }
        cmd.CommandText = sb.ToString();
        return cmd;
    }

    internal static int Ejecutar(SqliteConnection db, string sql, params object?[] args)
    {
        using var cmd = Comando(db, sql, args);
        return cmd.ExecuteNonQuery();
    }

    /// <summary>Todas las filas de una consulta (valores <c>long</c>, <c>double</c>, <c>string</c> o <c>null</c>).</summary>
    internal static List<object?[]> Filas(SqliteConnection db, string sql, params object?[] args)
    {
        using var cmd = Comando(db, sql, args);
        using var rd = cmd.ExecuteReader();
        var res = new List<object?[]>();
        while (rd.Read())
        {
            var fila = new object?[rd.FieldCount];
            for (var i = 0; i < fila.Length; i++)
            {
                fila[i] = rd.IsDBNull(i) ? null : rd.GetValue(i);
            }
            res.Add(fila);
        }
        return res;
    }

    /// <summary>¿Hay una transacción abierta en la conexión? (<c>db.in_transaction</c> de Python.)</summary>
    internal static bool EnTransaccion(SqliteConnection db) => raw.sqlite3_get_autocommit(db.Handle) == 0;

    // ------------------------------------------------------------------ mantenimiento del WAL

    /// <summary>
    /// Mantenimiento del WAL desde una conexión propia (el escritor nunca hace checkpoint dentro de su commit): cada
    /// segundo, si hay WAL &gt; 1 MiB, pasó un minuto o hay backlog, un checkpoint PASSIVE (no bloquea); si lo pendiente de
    /// copiar (<see cref="WalBacklog"/>) llega a <see cref="AlmacenConstantes.WalRestartBytes"/>, un RESTART para que el
    /// escritor reinicie el WAL (un PASSIVE a secas no basta: con ingesta continua nunca alcanza el final).
    /// </summary>
    private void BucleMantenimiento()
    {
        SqliteConnection? conn = null;
        var pagina = 4096;
        var ultimo = Reloj();
        while (!_paraMantenimiento.Wait(1000))
        {
            long tam;
            try
            {
                tam = new FileInfo(Ruta + "-wal").Length;
            }
            catch (IOException)
            {
                tam = 0;
            }
            if (tam < (1 << 20) && Reloj() - ultimo < 60 && WalBacklog == 0)
            {
                continue;
            }
            try
            {
                if (conn is null)
                {
                    conn = Abrir(Ruta, SqliteOpenMode.ReadWrite);
                    Ejecutar(conn, "PRAGMA wal_autocheckpoint=0");
                    Ejecutar(conn, "PRAGMA busy_timeout=60000");
                    pagina = Convert.ToInt32(Filas(conn, "PRAGMA page_size")[0][0], CultureInfo.InvariantCulture);
                }
                var ck = Filas(conn, "PRAGMA wal_checkpoint(PASSIVE)")[0];
                var log = (long)ck[1]!;
                var copiado = (long)ck[2]!;
                WalBacklog = Math.Max(0, log - copiado) * pagina;
                if (WalBacklog >= AlmacenConstantes.WalRestartBytes)
                {
                    Filas(conn, "PRAGMA wal_checkpoint(RESTART)");
                    WalBacklog = 0;
                }
                ultimo = Reloj();
            }
            catch (Exception ex) when (ex is SqliteException or IOException or InvalidOperationException)
            {
                conn?.Dispose();
                conn = null;
            }
        }
        conn?.Dispose();
    }

    // ------------------------------------------------------------------ lectores (pool)

    private SqliteConnection NuevoLector()
    {
        var c = Abrir(Ruta, SqliteOpenMode.ReadWrite);
        Ejecutar(c, "PRAGMA query_only=ON");
        Ejecutar(c, "PRAGMA busy_timeout=30000");
        Ejecutar(c, "PRAGMA cache_size=-20000");
        Ejecutar(c, "PRAGMA temp_store=MEMORY");
        return c;
    }

    /// <summary>
    /// Presta una conexión de solo lectura del pool. Con <paramref name="presupuestoS"/> instala un
    /// <c>sqlite3_progress_handler</c> que aborta la consulta (<c>SqliteException</c>, código 9 «interrupted») al pasar
    /// el plazo, igual que el <c>set_progress_handler</c> del Python. Se devuelve al pool al hacer <c>Dispose</c>.
    /// </summary>
    internal LectorPrestado PrestarLector(double? presupuestoS = null)
    {
        if (!_pool.TryPop(out var conn))
        {
            conn = NuevoLector();
        }
        if (presupuestoS is > 0)
        {
            var fin = Stopwatch.GetTimestamp() + (long)(presupuestoS.Value * Stopwatch.Frequency);
            raw.sqlite3_progress_handler(conn.Handle, ProgresoCadaInstrucciones,
                _ => Stopwatch.GetTimestamp() > fin ? 1 : 0, null);
        }
        return new LectorPrestado(this, conn);
    }

    private void DevolverLector(SqliteConnection conn)
    {
        try
        {
            raw.sqlite3_progress_handler(conn.Handle, 0, null, null);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            conn.Dispose();
            return;
        }
        if (_cerrado == 0 && _pool.Count < MaxLectoresEnPool)
        {
            _pool.Push(conn);
        }
        else
        {
            conn.Dispose();
        }
    }

    /// <summary>Conexión de solo lectura prestada por el pool (ver <see cref="PrestarLector"/>).</summary>
    internal sealed class LectorPrestado(EventStore almacen, SqliteConnection conn) : IDisposable
    {
        private int _devuelto;

        public SqliteConnection Conn => conn;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _devuelto, 1) == 0)
            {
                almacen.DevolverLector(conn);
            }
        }
    }

    // ------------------------------------------------------------------ cierre

    /// <summary>Para el mantenimiento y cierra todas las conexiones (equivale a <c>close()</c>).</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _cerrado, 1) != 0)
        {
            return;
        }
        _paraMantenimiento.Set();
        _mantenimiento.Join(5000);
        lock (WLock)
        {
            FlushRes();
            Db.Dispose();
        }
        while (_pool.TryPop(out var c))
        {
            c.Dispose();
        }
    }
}
