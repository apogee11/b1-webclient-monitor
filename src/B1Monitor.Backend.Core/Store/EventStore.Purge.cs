using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.Sqlite;

namespace B1Monitor.Backend.Core.Store;

public sealed partial class EventStore
{
    private const string ColumnasEvents = "id,rev,ts,te,service,kind,cls,ext,dur,url,sess,trace,detector,detector_local_id,data";
    private const int TrozoRecursos = 300;

    private readonly object _purgaLock = new();       // una sola purga a la vez (_purge_lock de Python)
    private readonly object _estadoPurgaLock = new();
    private string _purgaEstado = "idle";
    private long _purgaBorradas;
    private double? _purgaCorte;
    private string? _purgaMotivo;
    private long _eventsEst = -1;

    /// <summary>Número aproximado de eventos tras la última purga (null = aún desconocido).</summary>
    public long? EventsEst
    {
        get
        {
            var v = Interlocked.Read(ref _eventsEst);
            return v < 0 ? null : v;
        }
    }

    /// <summary>
    /// Estado de la purga con las claves y el orden de <c>purge_state</c> de Python: <c>state</c> (idle|running|done),
    /// <c>deleted</c>, <c>cutoff</c> y <c>reason</c>. Es una copia: cambiarla no afecta al almacén.
    /// </summary>
    public Dictionary<string, object?> PurgeState
    {
        get
        {
            lock (_estadoPurgaLock)
            {
                return new Dictionary<string, object?>
                {
                    ["state"] = _purgaEstado, ["deleted"] = _purgaBorradas, ["cutoff"] = _purgaCorte, ["reason"] = _purgaMotivo,
                };
            }
        }
    }

    /// <summary><c>purge_state.update(state=..., deleted=..., cutoff=..., reason=...)</c>.</summary>
    internal void FijarPurga(string estado, long borradas, double? corte, string? motivo)
    {
        lock (_estadoPurgaLock)
        {
            _purgaEstado = estado;
            _purgaBorradas = borradas;
            _purgaCorte = corte;
            _purgaMotivo = motivo;
        }
    }

    private void PurgaEstado(string estado)
    {
        lock (_estadoPurgaLock)
        {
            _purgaEstado = estado;
        }
    }

    private void PurgaBorradas(long n)
    {
        lock (_estadoPurgaLock)
        {
            _purgaBorradas = n;
        }
    }

    // ------------------------------------------------------------------ tamaño / estado

    /// <summary><c>{db_mb, file_mb, free_mb}</c> (MB con un decimal; <c>file_mb</c> incluye el WAL).</summary>
    public Dictionary<string, object?> SizeInfo()
    {
        long pc;
        long fc;
        long ps;
        using (var l = PrestarLector())
        {
            pc = Convert.ToInt64(Filas(l.Conn, "PRAGMA page_count")[0][0], CultureInfo.InvariantCulture);
            fc = Convert.ToInt64(Filas(l.Conn, "PRAGMA freelist_count")[0][0], CultureInfo.InvariantCulture);
            ps = Convert.ToInt64(Filas(l.Conn, "PRAGMA page_size")[0][0], CultureInfo.InvariantCulture);
        }
        return new Dictionary<string, object?>
        {
            ["db_mb"] = RedondeoPython.Redondear((pc - fc) * ps / 1048576.0, 1),
            ["file_mb"] = RedondeoPython.Redondear((pc * ps + TamanoWal()) / 1048576.0, 1),
            ["free_mb"] = RedondeoPython.Redondear(fc * ps / 1048576.0, 1),
        };
    }

    /// <summary><c>size_info</c> más <c>events_est</c>, <c>purge</c> y <c>retention_from</c> (mismo orden que Python).</summary>
    public Dictionary<string, object?> Stats()
    {
        var s = SizeInfo();
        s["events_est"] = EventsEst;
        s["purge"] = PurgeState;
        s["retention_from"] = RetentionFloor();
        return s;
    }

    /// <summary>
    /// MB que cuentan para <c>max_db_mb</c>: páginas en uso + WAL. El fichero WAL no encoge al borrar (queda hasta
    /// <c>journal_size_limit</c>, 64 MB), así que con <paramref name="tope"/> solo suma hasta el 10 % de este: si no, un tope pequeño
    /// lo vaciaría todo sin poder bajar nunca de ahí. Sin tope suma el WAL entero (medida real en disco).
    /// </summary>
    public double UsedMb(double? tope = null)
    {
        var wal = TamanoWal() / 1048576.0;
        return Convert.ToDouble(SizeInfo()["db_mb"], CultureInfo.InvariantCulture) + (tope is { } t ? Math.Min(wal, 0.1 * t) : wal);
    }

    private long TamanoWal()
    {
        try
        {
            return new FileInfo(Ruta + "-wal").Length;
        }
        catch (IOException)
        {
            return 0;
        }
    }

    // ------------------------------------------------------------------ purga

    /// <summary>
    /// Purga masiva por RECONSTRUCCIÓN: copia lo que se conserva (<c>ts &gt;= corte</c>), DROP de la tabla (libera todas sus
    /// páginas sin tocarlas) y la recrea. Borrar fila a fila millones de filas con índices de claves aleatorias (trace)
    /// reescribe casi todas las páginas muchas veces; esto cuesta O(filas conservadas). Mantiene ids y el contador
    /// AUTOINCREMENT. Llamar con <see cref="WLock"/> tomado. Devuelve las filas borradas.
    /// </summary>
    private long ReconstruirEventsBloqueado(double corte)
    {
        var db = Db;
        var antes = (long)Filas(db, "SELECT COUNT(*) FROM events")[0][0]!;
        Ejecutar(db, "BEGIN IMMEDIATE");
        try
        {
            Ejecutar(db, "DROP TABLE IF EXISTS events_keep");
            Ejecutar(db, $"CREATE TABLE events_keep AS SELECT {ColumnasEvents} FROM events WHERE ts>=?", corte);
            var conservadas = (long)Filas(db, "SELECT COUNT(*) FROM events_keep")[0][0]!;
            var fs = Filas(db, "SELECT seq FROM sqlite_sequence WHERE name='events'");
            var seq = fs.Count > 0 && fs[0][0] is { } v ? Convert.ToInt64(v, CultureInfo.InvariantCulture) : 0;
            Ejecutar(db, "DROP TABLE events");
            CrearTablaEvents(db);
            Ejecutar(db, $"INSERT INTO events({ColumnasEvents}) SELECT {ColumnasEvents} FROM events_keep ORDER BY id");
            CrearIndicesEvents(db);
            Ejecutar(db, "DROP TABLE events_keep");
            if (seq != 0)
            {
                if (Filas(db, "SELECT 1 FROM sqlite_sequence WHERE name='events'").Count > 0)
                {
                    Ejecutar(db, "UPDATE sqlite_sequence SET seq=MAX(seq,?) WHERE name='events'", seq);
                }
                else
                {
                    Ejecutar(db, "INSERT INTO sqlite_sequence(name,seq) VALUES('events',?)", seq);
                }
            }
            Ejecutar(db, "COMMIT");
            return antes - conservadas;
        }
        catch
        {
            if (EnTransaccion(db))
            {
                Ejecutar(db, "ROLLBACK");
            }
            throw;
        }
    }

    /// <summary>
    /// Devuelve al disco las páginas libres tras una purga grande, en rodajas pequeñas (cada una retiene el lock de
    /// escritura ~0,1-0,3 s) y cediendo entre ellas. <c>incremental_vacuum(N)</c> da un paso por fila devuelta: hay que
    /// leer el resultado hasta el final (un <c>ExecuteNonQuery</c> a secas no libera nada).
    /// </summary>
    private void LiberarPaginas(double maxSegundos = 900, int rodajaPaginas = 500)
    {
        var reloj = Stopwatch.StartNew();
        while (reloj.Elapsed.TotalSeconds < maxSegundos && _cerrado == 0)
        {
            lock (WLock)
            {
                var fc = Convert.ToInt64(Filas(Db, "PRAGMA freelist_count")[0][0], CultureInfo.InvariantCulture);
                if (fc < 64)
                {
                    return;
                }
                using var cmd = Comando(Db, $"PRAGMA incremental_vacuum({rodajaPaginas.ToString(CultureInfo.InvariantCulture)})");
                using var rd = cmd.ExecuteReader();
                while (rd.Read())
                {
                }
            }
            EsperarWal();
            Thread.Sleep(20);
        }
    }

    /// <summary>
    /// Que el borrado no adelante al checkpointer: si el WAL ya es grande, espera (hasta <paramref name="maxEsperaS"/> s) a
    /// que el mantenimiento lo reduzca; así el RESTART bloqueante rara vez salta en mitad de la ingesta.
    /// </summary>
    private void EsperarWal(double maxEsperaS = 10.0)
    {
        var reloj = Stopwatch.StartNew();
        while (WalBacklog > AlmacenConstantes.WalRestartBytes * 0.5 && reloj.Elapsed.TotalSeconds < maxEsperaS && _cerrado == 0)
        {
            Thread.Sleep(100);
        }
    }

    /// <summary>
    /// Borra lo anterior al suelo de retención (y, si hay tope de disco, adelanta el corte) en trozos de hasta
    /// <see cref="AlmacenConstantes.PurgeChunk"/> filas cediendo el lock. Devuelve las filas de <c>events</c> borradas.
    /// </summary>
    /// <param name="motivo"><c>auto</c> (periódica; no hace nada si no hay qué borrar) u otro (siempre corre y lo anota).</param>
    public long PurgeRun(string motivo = "auto", double? now = null)
    {
        lock (_purgaLock)
        {
            var ahora = now is { } n0 && n0 != 0 ? n0 : Reloj();
            var corte = RetentionFloor(ahora);
            var porque = motivo;
            var tope = MaxDbMb;
            if (tope != 0)
            {
                var usado = UsedMb(tope);
                if (usado > tope)
                {
                    using var l = PrestarLector();
                    var r = Filas(l.Conn, "SELECT MIN(ts) FROM events");
                    if (r.Count > 0 && r[0][0] is { } mn)
                    {
                        var min = Convert.ToDouble(mn, CultureInfo.InvariantCulture);
                        // Recorta lo más antiguo hasta bajar al 90 % del tope (mín. 10 %, máx. 90 % del rango): nunca lo nuevo.
                        // shortcut: asume densidad uniforme en el tiempo; si no, la siguiente purga (cada purge_interval) sigue recortando.
                        var fraccion = Math.Clamp(1 - 0.9 * tope / usado, 0.1, 0.9);
                        corte = Math.Max(corte, min + (ahora - min) * fraccion);
                        porque = "max_db_mb";
                    }
                }
            }
            using (var l = PrestarLector())
            {
                var db = l.Conn;
                var pendiente = Filas(db, "SELECT 1 FROM events WHERE ts<? LIMIT 1", corte).Count > 0;
                var otro = Filas(db,
                                 "SELECT 1 FROM res_samples WHERE (tier=1 AND ts<?) OR (tier=0 AND ts<?) LIMIT 1",
                                 corte, Math.Max(corte, ahora - AlmacenConstantes.Res0KeepS)).Count > 0
                           || Filas(db, "SELECT 1 FROM agg_n600 WHERE b<? LIMIT 1", (long)Math.Floor(corte / 600)).Count > 0
                           || Filas(db, "SELECT 1 FROM agg_n60 WHERE b<? LIMIT 1",
                               (long)Math.Floor(Math.Max(corte, ahora - AlmacenConstantes.Agg60KeepS) / 60)).Count > 0;
                if (!pendiente && !otro && motivo == "auto" && porque == "auto")
                {
                    Interlocked.Exchange(ref _eventsEst, (long)Filas(db, "SELECT COUNT(*) FROM events")[0][0]!);
                    return 0;
                }
            }
            FijarPurga("running", 0, corte, porque);
            long borradas = 0;
            try
            {
                long total;
                long conservadas;
                using (var l = PrestarLector())
                {
                    total = (long)Filas(l.Conn, "SELECT COUNT(*) FROM events")[0][0]!;
                    conservadas = (long)Filas(l.Conn, "SELECT COUNT(*) FROM (SELECT 1 FROM events WHERE ts>=? LIMIT ?)",
                        corte, (long)AlmacenConstantes.RebuildMaxKept + 1)[0][0]!;
                }
                var trozo = 1000;
                if (conservadas <= AlmacenConstantes.RebuildMaxKept && total - conservadas >= AlmacenConstantes.RebuildMinDelete
                    && conservadas < 0.3 * total)
                {
                    lock (WLock)
                    {
                        borradas = ReconstruirEventsBloqueado(corte);
                    }
                    PurgaBorradas(borradas);
                    trozo = 0;
                }
                while (trozo > 0 && _cerrado == 0)
                {
                    var t0 = Stopwatch.GetTimestamp();
                    int n;
                    lock (WLock)
                    {
                        n = Ejecutar(Db, "DELETE FROM events WHERE id IN (SELECT id FROM events WHERE ts<? LIMIT ?)", corte, (long)trozo);
                    }
                    var el = Math.Max(Stopwatch.GetElapsedTime(t0).TotalSeconds, 1e-4);
                    borradas += n;
                    PurgaBorradas(borradas);
                    if (n < trozo)
                    {
                        break;
                    }
                    // trozo adaptativo: objetivo ~250 ms reteniendo el lock (tope PurgeChunk filas)
                    trozo = (int)Math.Min(AlmacenConstantes.PurgeChunk, Math.Max(200, trozo * 0.25 / el));
                    EsperarWal();
                    Thread.Sleep(30);
                }
                lock (WLock)
                {
                    var db = Db;
                    foreach (var res in AlmacenConstantes.Tiers)
                    {
                        var cb = (long)Math.Floor(corte / res);
                        if (res == 60)
                        {
                            cb = Math.Max(cb, (long)Math.Floor((ahora - AlmacenConstantes.Agg60KeepS) / 60));
                        }
                        Ejecutar(db, $"DELETE FROM agg_n{res} WHERE b<?", cb);
                        Ejecutar(db, $"DELETE FROM agg_h{res} WHERE b<?", cb);
                    }
                    Ejecutar(db, "DELETE FROM session_touch WHERE minute<?", (long)Math.Floor(corte / 60));
                    Ejecutar(db, "DELETE FROM sessions WHERE last_seen<?", corte);
                    Ejecutar(db, "DELETE FROM avail_iv WHERE t1 IS NOT NULL AND t1<?", corte);
                }
                // muestras de recursos (filas de ~4 KB): en trozos pequeños, fuera del lock largo
                foreach (var (tier, lim) in new[] { (0L, Math.Max(corte, ahora - AlmacenConstantes.Res0KeepS)), (1L, corte) })
                {
                    while (_cerrado == 0)
                    {
                        int n;
                        lock (WLock)
                        {
                            n = Ejecutar(Db,
                                "DELETE FROM res_samples WHERE id IN (SELECT id FROM res_samples WHERE tier=? AND ts<? LIMIT 300)",
                                tier, lim);
                        }
                        if (n < TrozoRecursos)
                        {
                            break;
                        }
                        EsperarWal();
                        Thread.Sleep(20);
                    }
                }
                using (var l = PrestarLector())
                {
                    Interlocked.Exchange(ref _eventsEst, (long)Filas(l.Conn, "SELECT COUNT(*) FROM events")[0][0]!);
                }
                PurgaEstado("done");
                if (borradas > 0)
                {
                    LiberarPaginas();       // tras marcar 'done': devolver espacio al disco es secundario
                }
            }
            catch
            {
                PurgaEstado("idle");
                throw;
            }
            return borradas;
        }
    }

    // ------------------------------------------------------------------ borrado total

    /// <summary>
    /// Borra TODO el histórico (events, agregados, recursos, sesiones, caídas) conservando el contador de ids de events y
    /// vacía el estado en memoria (recursos, disponibilidad, estimación y estado de la purga), de modo que el almacén se
    /// comporta como uno nuevo. Devuelve <c>{deleted_events, freed_mb}</c>.
    /// </summary>
    public Dictionary<string, object?> ClearAll()
    {
        double antes;
        long n;
        lock (WLock)
        {
            var db = Db;
            antes = Convert.ToDouble(SizeInfo()["file_mb"], CultureInfo.InvariantCulture);
            n = (long)Filas(db, "SELECT COUNT(*) FROM events")[0][0]!;
            var fs = Filas(db, "SELECT seq FROM sqlite_sequence WHERE name='events'");
            var seq = fs.Count > 0 && fs[0][0] is { } v ? Convert.ToInt64(v, CultureInfo.InvariantCulture) : 0;
            Ejecutar(db, "BEGIN IMMEDIATE");
            try
            {
                Ejecutar(db, "DROP TABLE events");
                foreach (var r in AlmacenConstantes.Tiers)
                {
                    Ejecutar(db, $"DROP TABLE agg_n{r}");
                    Ejecutar(db, $"DROP TABLE agg_h{r}");
                }
                Ejecutar(db, "DROP TABLE res_samples");
                Ejecutar(db, "DROP TABLE sessions");
                Ejecutar(db, "DROP TABLE session_touch");
                Ejecutar(db, "DROP TABLE avail_iv");
                Ejecutar(db, "COMMIT");
            }
            catch
            {
                if (EnTransaccion(db))
                {
                    Ejecutar(db, "ROLLBACK");
                }
                throw;
            }
            CrearEsquema();
            if (seq != 0)
            {
                Ejecutar(db, "DELETE FROM sqlite_sequence WHERE name='events'");
                Ejecutar(db, "INSERT INTO sqlite_sequence(name,seq) VALUES('events',?)", seq);
            }
            _resLast.Clear();
            _resMin.Clear();
            _resAccT.Clear();
            lock (AvailLock)
            {
                AvailOpen.Clear();
                AvailLast.Clear();
                AvailSaved.Clear();
            }
            Interlocked.Exchange(ref _eventsEst, 0);
            FijarPurga("idle", 0, null, null);
        }
        LiberarPaginas(300, 2000);
        lock (WLock)
        {
            Filas(Db, "PRAGMA wal_checkpoint(TRUNCATE)");
        }
        var despues = Convert.ToDouble(SizeInfo()["file_mb"], CultureInfo.InvariantCulture);
        return new Dictionary<string, object?>
        {
            ["deleted_events"] = n, ["freed_mb"] = RedondeoPython.Redondear(Math.Max(0.0, antes - despues), 1),
        };
    }

    /// <summary>Alias de <see cref="ClearAll"/> (compatibilidad con el código anterior).</summary>
    public Dictionary<string, object?> Clear() => ClearAll();

    /// <summary>Borra todo el histórico y devuelve cuántos eventos había.</summary>
    public long PurgeAll() => (long)ClearAll()["deleted_events"]!;

    /// <summary>Borra los eventos con <c>ts</c> anterior a <paramref name="corte"/> (sin tocar agregados) de una sola vez.</summary>
    public long PurgeOlderThan(double corte)
    {
        lock (WLock)
        {
            return Ejecutar(Db, "DELETE FROM events WHERE ts IS NOT NULL AND ts < ?", corte);
        }
    }
}
