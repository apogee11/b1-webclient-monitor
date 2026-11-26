using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using B1Monitor.Backend.Core.Sessions;
using B1Monitor.Backend.Core.Store;
using B1Monitor.Contracts;

namespace B1Monitor.Backend.Core;

/// <summary>Parámetros del agregador (las claves de <c>config.json</c> del backend Python con el mismo nombre y defecto).</summary>
public sealed class AggregatorOptions
{
    public int RingEvents { get; init; } = 800;
    public long RingBytesBudget { get; init; } = 5_000_000;
    public double FullFlushInterval { get; init; } = 0.5;
    public int UiSnapshotEvents { get; init; } = 700;
    public int ResourceSnapshot { get; init; } = 60;
    public int ResourceHistory { get; init; } = 200;
    public double PersistIntervalSeconds { get; init; } = 10;

    /// <summary>Carpeta de los JSONL diarios con eventos completos (<c>--save</c>); null = no se guarda.</summary>
    public string? SaveDir { get; init; }
}

/// <summary>Estadísticas de ingesta por detector.</summary>
public sealed class IngestStat
{
    public long Events;
    public double? LastSeen;
}

/// <summary>Un elemento de un paquete SSE: <c>["ev", fila]</c>, <c>["res", muestra]</c> o <c>["stat", estado]</c>.</summary>
public sealed record ItemFull(string Tipo, object? Carga);

/// <summary>Paquete del canal <c>full</c> (evento SSE <c>batch</c>).</summary>
public sealed class PaqueteFull
{
    public double T { get; init; }
    public required IReadOnlyList<string> Schema { get; init; }
    public required IReadOnlyList<ItemFull> Items { get; init; }
    public long? Hwm { get; init; }

    /// <summary>Forma JSON idéntica a la del Python (<c>hwm</c> solo si es distinto de cero).</summary>
    public Dictionary<string, object?> ComoDiccionario()
    {
        var d = new Dictionary<string, object?>
        {
            ["t"] = T,
            ["schema"] = Schema,
            ["items"] = Items.Select(i => (object?)new List<object?> { i.Tipo, i.Carga }).ToList(),
        };
        if (Hwm is > 0)
        {
            d["hwm"] = Hwm;
        }
        return d;
    }
}

/// <summary>Resultado de <see cref="Aggregator.SuscribirFull"/>.</summary>
public sealed class SuscripcionFull
{
    public required ChannelReader<PaqueteFull> Cola { get; init; }
    public required IReadOnlyList<string> Schema { get; init; }
    public required List<List<object?>> Filas { get; init; }
    public bool Hueco { get; init; }
    public bool Reanudada { get; init; }
    public long Hwm { get; init; }
    internal Channel<PaqueteFull> Canal { get; init; } = null!;
}

/// <summary>
/// Agregador central (ex-<c>Hub</c>): sesiones + SQLite central + anillo en memoria + difusión SSE <c>full</c>.
/// Los detectores EMPUJAN sus eventos (<see cref="IngestPush"/>); la identidad es <c>(detector, local_id)</c> y el id
/// global lo asigna el almacén. Orden obligatorio al publicar: (1) sesiones sobre el evento completo, (2) almacén con
/// solo los campos de <see cref="SummaryKeys"/>, (3) anillo y canales con el id definitivo.
/// </summary>
public sealed class Aggregator : IDisposable
{
    public const int UrlMax = SummaryKeys.UrlMax;
    public const int LeanWeight = 280;
    private const int ColaSuscriptor = 32;
    private static readonly string[] Pesados = ["req_headers", "res_headers", "req_body", "res_body"];

    private readonly object _lock = new();
    private readonly OrderedDictionary<long, Evento> _ring = [];
    private readonly Dictionary<long, List<object?>> _fullPending = [];
    private readonly List<object?> _fullRes = [];
    private readonly LinkedList<object?> _resHist = [];
    private readonly int _resHistMax;
    private readonly HashSet<Channel<PaqueteFull>> _suscriptores = [];
    private readonly Dictionary<string, double> _resLastT = [];
    private readonly ConcurrentDictionary<string, IngestStat> _ingestStats = new(StringComparer.Ordinal);
    private readonly Func<double> _reloj;
    private readonly AggregatorOptions _opciones;
    private readonly CancellationTokenSource _parar = new();
    private readonly Thread _hiloFull;
    private readonly Thread _hiloPersist;
    private object? _fullStat;
    private long _ringBytes;
    private long _total;
    private long _maxId;
    private long _siguienteId;
    private long _erroresAlmacen;
    private DateTime _diaGuardado = DateTime.MinValue;
    private StreamWriter? _guardado;
    private readonly Action<string> _log;

    public Aggregator(AggregatorOptions opciones, EventStore? store, Func<double>? reloj = null, Action<string>? log = null)
    {
        _opciones = opciones;
        Store = store;
        _reloj = reloj ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0);
        _log = log ?? (_ => { });
        Sessions = new SessionTracker(_reloj);
        FullInterval = Math.Max(0.5, opciones.FullFlushInterval <= 0 ? 2.0 : opciones.FullFlushInterval);
        PersistInterval = Math.Max(1.0, opciones.PersistIntervalSeconds <= 0 ? 10.0 : opciones.PersistIntervalSeconds);
        UiSnapshot = Math.Max(50, opciones.UiSnapshotEvents);
        ResSnapshot = Math.Max(10, opciones.ResourceSnapshot);
        _resHistMax = Math.Max(10, opciones.ResourceHistory);
        if (store is not null)
        {
            try
            {
                // Restaurar sesiones recientes (sin ids crudos: ver SessionTracker).
                Sessions.Restore(store.SessionsLoadRecent(_reloj() - 24 * 3600));
                _maxId = store.MaxId();
            }
            catch (Exception e)
            {
                _log($"aggregator: could not restore sessions: {e.Message}");
            }
        }
        _hiloFull = new Thread(BucleFull) { Name = "agg-full-flush", IsBackground = true };
        _hiloFull.Start();
        _hiloPersist = new Thread(BucleSesiones) { Name = "agg-persist", IsBackground = true };
        _hiloPersist.Start();
    }

    public EventStore? Store { get; }

    public SessionTracker Sessions { get; }

    public double FullInterval { get; }

    public double PersistInterval { get; }

    public int UiSnapshot { get; }

    public int ResSnapshot { get; }

    /// <summary>Eventos que hay ahora en el anillo.</summary>
    public int RingCount { get { lock (_lock) { return _ring.Count; } } }

    public long RingBytes { get { lock (_lock) { return _ringBytes; } } }

    /// <summary>Eventos nuevos o actualizados publicados desde el arranque.</summary>
    public long Total { get { lock (_lock) { return _total; } } }

    /// <summary>Copia de los eventos del anillo, del más antiguo al más reciente.</summary>
    internal List<Evento> RingValores()
    {
        lock (_lock)
        {
            return _ring.Values.Select(e => e.Clonar()).ToList();
        }
    }

    public long StoreErrors => Interlocked.Read(ref _erroresAlmacen);

    /// <summary>Copia de las estadísticas de ingesta por detector.</summary>
    public Dictionary<string, (long Events, double? LastSeen)> IngestStats() =>
        _ingestStats.ToDictionary(kv => kv.Key, kv => (kv.Value.Events, kv.Value.LastSeen), StringComparer.Ordinal);

    public (long Events, double? LastSeen)? IngestStatDe(string detector) =>
        _ingestStats.TryGetValue(detector, out var s) ? (s.Events, s.LastSeen) : null;

    /// <summary>Historial reciente de muestras de recursos (para el <c>snapshot</c> SSE).</summary>
    public List<object?> ResHistoria()
    {
        lock (_lock)
        {
            return _resHist.TakeLast(ResSnapshot).ToList();
        }
    }

    // ------------------------------------------------------------------ entrada push
    /// <summary>
    /// Eventos que un detector acaba de empujar (<c>POST /api/ingest</c>), resumidos o completos. Devuelve
    /// (eventos aceptados, muestras de recursos).
    /// </summary>
    public (int Eventos, int Recursos) IngestPush(string detector, IEnumerable<object?>? events, IEnumerable<JsonElement>? res = null,
        JsonElement? avail = null)
    {
        var stat = _ingestStats.GetOrAdd(detector, _ => new IngestStat());
        stat.LastSeen = _reloj();
        var items = new List<(Evento Ev, string? Detector, long? LocalId)>();
        foreach (var raw in events ?? [])
        {
            if (raw is not Evento bruto || !bruto.TryGetValue("local_id", out var lid) || lid is null)
            {
                continue;
            }
            if (!TryEntero(lid, out var localId))
            {
                continue;
            }
            var ev = new Evento();
            foreach (var kv in bruto)
            {
                if (kv.Key is not ("detector" or "local_id" or "sess" or "rev" or "id"))
                {
                    ev[kv.Key] = kv.Value;
                }
            }
            ev["_detector"] = detector;
            ev["_local_id"] = localId;
            items.Add((ev, detector, localId));
        }
        if (items.Count > 0)
        {
            PublishMany(items);
            Interlocked.Add(ref stat.Events, items.Count);
        }
        var nRes = res is null ? 0 : IngestRes(detector, res);
        if (avail is { ValueKind: JsonValueKind.Object } a && Store is not null)
        {
            try
            {
                Store.AvailApply(detector, a);
            }
            catch (Exception)
            {
                Interlocked.Increment(ref _erroresAlmacen);
            }
        }
        return (items.Count, nRes);
    }

    /// <summary>Muestras de recursos del detector: persistencia idempotente + difusión SSE (solo las recientes).</summary>
    /// <summary>Recibe (detector, t, CPU %, memoria %) de cada muestra; la usa el aviso de uso alto.</summary>
    public Action<string, double, double, double?>? AlMuestraRecursos { get; set; }

    private void AvisarUso(string detector, double t, JsonElement smp)
    {
        if (AlMuestraRecursos is null || !smp.TryGetProperty("sys", out var sys) || sys.ValueKind != JsonValueKind.Object
            || !sys.TryGetProperty("cpu", out var c) || c.ValueKind != JsonValueKind.Number)
        {
            return;
        }
        double? mem = sys.TryGetProperty("mem_used", out var u) && u.ValueKind == JsonValueKind.Number
            && sys.TryGetProperty("mem_total", out var tot) && tot.ValueKind == JsonValueKind.Number && tot.GetDouble() > 0
            ? u.GetDouble() / tot.GetDouble() * 100 : null;
        AlMuestraRecursos(detector, t, c.GetDouble(), mem);
    }

    public int IngestRes(string detector, IEnumerable<JsonElement> muestras)
    {
        var n = 0;
        foreach (var smp in muestras)
        {
            if (smp.ValueKind != JsonValueKind.Object || !smp.TryGetProperty("t", out var tEl) || tEl.ValueKind != JsonValueKind.Number)
            {
                continue;
            }
            var t = tEl.GetDouble();
            if (Store is not null)
            {
                try
                {
                    Store.PutRes(detector, smp);
                }
                catch (Exception)
                {
                    Interlocked.Increment(ref _erroresAlmacen);
                }
            }
            n++;
            AvisarUso(detector, t, smp);
            lock (_lock)
            {
                if (t > _resLastT.GetValueOrDefault(detector, 0))
                {
                    _resLastT[detector] = t;
                    if (t >= _reloj() - 120)
                    {
                        var copia = ValorJson.Convertir(smp) as Dictionary<string, object?> ?? [];
                        copia["detector"] = detector;
                        Broadcast("res", copia);
                    }
                }
            }
        }
        return n;
    }

    private static bool TryEntero(object v, out long l)
    {
        switch (v)
        {
            case long x:
                l = x;
                return true;
            case int i:
                l = i;
                return true;
            case double d when d == Math.Floor(d) && Math.Abs(d) < 9e15:
                l = (long)d;
                return true;
            case string s when long.TryParse(s.Trim(), out var p):
                l = p;
                return true;
            default:
                l = 0;
                return false;
        }
    }

    // ------------------------------------------------------------------ publicación
    public void Publish(Evento ev, string? detector = null, long? localId = null) => PublishMany([(ev, detector, localId)]);

    public void PublishMany(List<(Evento Ev, string? Detector, long? LocalId)> items)
    {
        lock (_lock)
        {
            foreach (var (ev, _, _) in items)
            {
                try
                {
                    Sessions.Observe(ev);
                }
                catch (Exception)
                {
                    // la identificación de sesiones nunca debe impedir publicar
                }
            }
            List<ResultadoPut>? resultados = null;
            if (Store is not null)
            {
                try
                {
                    resultados = Store.PutMany(items);
                }
                catch (Exception e)
                {
                    var n = Interlocked.Increment(ref _erroresAlmacen);
                    if (n <= 3 || n % 100 == 0)
                    {
                        _log($"aggregator: error persisting batch ({e.GetType().Name}: {e.Message})");
                    }
                }
            }
            for (var i = 0; i < items.Count; i++)
            {
                var ev = items[i].Ev;
                if (resultados is not null)
                {
                    var r = resultados[i];
                    if (r.Estado == EstadoPut.Duplicado)
                    {
                        continue;
                    }
                    ev["id"] = r.Id;
                    ev["rev"] = r.Rev;
                }
                else
                {
                    if (ev.Id is null)
                    {
                        ev["id"] = ++_siguienteId;
                    }
                    var id = ev.Id!.Value;
                    ev["rev"] = _ring.TryGetValue(id, out var prev) ? (prev.Entero("rev") ?? 0) + 1 : 1L;
                }
                PublicarUno(ev);
            }
        }
    }

    private void PublicarUno(Evento ev)
    {
        var id = ev.Id!.Value;
        if (id > _maxId)
        {
            _maxId = id;
        }
        var lean = ev.Resumen();
        lean["_w"] = (long)LeanWeight;
        if (_ring.TryGetValue(id, out var viejo))
        {
            _ringBytes -= viejo.Entero("_w") ?? 0;
        }
        else
        {
            _total++;
        }
        _ringBytes += LeanWeight;
        _ring[id] = lean;
        while (_ring.Count > _opciones.RingEvents || _ringBytes > _opciones.RingBytesBudget)
        {
            var primero = _ring.GetAt(0);
            _ring.RemoveAt(0);
            _ringBytes -= primero.Value.Entero("_w") ?? 0;
        }
        _fullPending[id] = lean.FilaResumen();
        if (_opciones.SaveDir is not null && ev.State is "done" or "closed" or "aborted" or "msg")
        {
            Guardar(ev);
        }
        foreach (var k in Pesados)
        {
            ev.Remove(k);
        }
    }

    public void Broadcast(string tipo, object? carga)
    {
        lock (_lock)
        {
            if (tipo == "res")
            {
                _fullRes.Add(carga);
                _resHist.AddLast(carga);
                while (_resHist.Count > _resHistMax)
                {
                    _resHist.RemoveFirst();
                }
            }
            else if (tipo == "stat")
            {
                _fullStat = carga;
            }
        }
    }

    // ------------------------------------------------------------------ canal SSE full
    private void BucleFull()
    {
        while (!_parar.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(FullInterval)))
        {
            try
            {
                FlushFull();
            }
            catch (Exception e)
            {
                _log($"aggregator: error emitting the full packet ({e.GetType().Name}: {e.Message})");
            }
        }
    }

    /// <summary>Emite un paquete a los suscriptores con todo lo pendiente (eventos, recursos, estado).</summary>
    public void FlushFull()
    {
        PaqueteFull pack;
        List<Channel<PaqueteFull>> subs;
        lock (_lock)
        {
            if (_fullPending.Count == 0 && _fullRes.Count == 0 && _fullStat is null)
            {
                return;
            }
            var items = new List<ItemFull>();
            long hwm = 0;
            foreach (var fila in _fullPending.Values)
            {
                items.Add(new ItemFull("ev", fila));
                if (fila[0] is long id && id > hwm)
                {
                    hwm = id;
                }
            }
            _fullPending.Clear();
            items.AddRange(_fullRes.Select(r => new ItemFull("res", r)));
            _fullRes.Clear();
            if (_fullStat is not null)
            {
                items.Add(new ItemFull("stat", _fullStat));
                _fullStat = null;
            }
            pack = new PaqueteFull
            {
                T = _reloj(),
                Schema = SummaryKeys.Todas,
                Items = items,
                Hwm = hwm > 0 ? hwm : null,
            };
            subs = [.. _suscriptores];
        }
        foreach (var c in subs)
        {
            if (!c.Writer.TryWrite(pack))
            {
                lock (_lock)
                {
                    _suscriptores.Remove(c);
                }
                c.Writer.TryComplete();
            }
        }
    }

    /// <summary>
    /// Alta de un suscriptor del canal <c>full</c>. Sin <paramref name="lastId"/>: snapshot del anillo. Con él
    /// (cabecera <c>Last-Event-ID</c>): solo los eventos con id mayor leídos de SQLite (tope 5000; <c>Hueco</c> si hay más).
    /// </summary>
    public SuscripcionFull SuscribirFull(long? lastId = null)
    {
        var canal = Channel.CreateBounded<PaqueteFull>(new BoundedChannelOptions(ColaSuscriptor)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
        });
        lock (_lock)
        {
            _suscriptores.Add(canal);
            List<List<object?>>? filas = null;
            var hueco = false;
            var reanudada = false;
            long hwm = 0;
            if (lastId is not null && Store is not null)
            {
                try
                {
                    var (f, h, mx) = Store.RowsAfterId(lastId.Value, 5000);
                    filas = f;
                    hueco = h;
                    reanudada = true;
                    hwm = mx;
                }
                catch (Exception)
                {
                    filas = null;
                }
            }
            if (filas is null)
            {
                filas = _ring.Values.TakeLast(UiSnapshot).Select(e => e.FilaResumen()).ToList();
                hwm = filas.Select(r => r[0] as long? ?? 0).DefaultIfEmpty(_maxId).Max();
            }
            return new SuscripcionFull
            {
                Cola = canal.Reader,
                Canal = canal,
                Schema = SummaryKeys.Todas,
                Filas = filas,
                Hueco = hueco,
                Reanudada = reanudada,
                Hwm = hwm,
            };
        }
    }

    public void Desuscribir(SuscripcionFull s)
    {
        lock (_lock)
        {
            _suscriptores.Remove(s.Canal);
        }
        s.Canal.Writer.TryComplete();
    }

    public int NumSuscriptores { get { lock (_lock) { return _suscriptores.Count; } } }

    // ------------------------------------------------------------------ lecturas
    /// <summary>Detalle para <c>GET /api/event/&lt;id&gt;</c>: lo que haya en la SQLite central (o el anillo).</summary>
    public Evento? Get(long id)
    {
        if (Store is not null)
        {
            try
            {
                var ev = Store.Get(id);
                if (ev is not null)
                {
                    return ev;
                }
            }
            catch (Exception)
            {
                // se cae al anillo
            }
        }
        lock (_lock)
        {
            return _ring.TryGetValue(id, out var e) ? e.SinInternos() : null;
        }
    }

    public List<Evento> ExportAll(int limit = 4000)
    {
        if (Store is not null)
        {
            try
            {
                return Store.ExportRecent(limit);
            }
            catch (Exception)
            {
                // se cae al anillo
            }
        }
        lock (_lock)
        {
            return _ring.Values.TakeLast(Math.Max(1, limit)).Select(e => e.SinInternos()).ToList();
        }
    }

    /// <summary>Borra TODO el histórico (anillo, canales, sesiones y SQLite). Devuelve <c>deleted_events</c> y <c>freed_mb</c>.</summary>
    public Dictionary<string, object?> Clear()
    {
        lock (_lock)
        {
            _ring.Clear();
            _ringBytes = 0;
            _fullPending.Clear();
            _fullRes.Clear();
            _fullStat = null;
            _resHist.Clear();
            _resLastT.Clear();
            _total = 0;
            try
            {
                Sessions.Clear();
            }
            catch (Exception)
            {
                // best-effort
            }
        }
        return Store?.ClearAll() ?? new Dictionary<string, object?> { ["deleted_events"] = 0L, ["freed_mb"] = 0.0 };
    }

    // ------------------------------------------------------------------ sesiones (write-behind)
    private void BucleSesiones()
    {
        var ultimoFlushRes = _reloj();
        while (!_parar.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(PersistInterval)))
        {
            PersistNow();
            if (Store is not null && _reloj() - ultimoFlushRes >= 30)
            {
                ultimoFlushRes = _reloj();
                try
                {
                    Store.FlushRes();
                }
                catch (Exception)
                {
                    // best-effort
                }
            }
        }
    }

    /// <summary>Escribe ahora las sesiones modificadas y los «toques» por minuto.</summary>
    public void PersistNow()
    {
        if (Store is null)
        {
            return;
        }
        try
        {
            var (rows, touches) = Sessions.Drain();
            if (rows.Count > 0 || touches.Count > 0)
            {
                Store.SessionsWrite(rows, touches);
            }
        }
        catch (Exception e)
        {
            Interlocked.Increment(ref _erroresAlmacen);
            _log($"aggregator: error persisting sessions ({e.GetType().Name}: {e.Message})");
        }
    }

    /// <summary>Sesiones ahora (<paramref name="at"/> nulo) o tal como estaban en el instante pedido.</summary>
    public Dictionary<string, object?> SessionsSnapshot(double? at = null)
    {
        var now = _reloj();
        if (at is null)
        {
            return Sessions.Snapshot();
        }
        var t = at.Value;
        if (Store is null || t >= now - 30)
        {
            return Sessions.Snapshot(Math.Min(t, now));
        }
        if (t < Store.RetentionFloor(now))
        {
            return new Dictionary<string, object?>
            {
                ["server_time"] = t,
                ["servicelayer"] = new List<object?>(),
                ["webclient"] = new List<object?>(),
                ["active_count"] = 0L,
                ["at"] = t,
            };
        }
        PersistNow();
        var rows = Store.SessionsAt(t);
        var vistas = SessionTracker.ViewsFromRows(rows, t);
        vistas["at"] = t;
        return vistas;
    }

    private void Guardar(Evento ev)
    {
        try
        {
            var hoy = DateTime.Now.Date;
            if (hoy != _diaGuardado)
            {
                _guardado?.Dispose();
                Directory.CreateDirectory(_opciones.SaveDir!);
                _guardado = new StreamWriter(Path.Combine(_opciones.SaveDir!, hoy.ToString("yyyy-MM-dd") + ".jsonl"), true,
                    new System.Text.UTF8Encoding(false));
                _diaGuardado = hoy;
            }
            _guardado!.WriteLine(System.Text.Encoding.UTF8.GetString(JsonContrato.Serializar(ev.SinInternos())));
            _guardado.Flush();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // el guardado en disco es best-effort
        }
    }

    private int _liberado;

    public void Dispose()
    {
        // idempotente: el host de servicios y Program.cs pueden liberar la aplicacion dos veces al parar el servicio
        if (Interlocked.Exchange(ref _liberado, 1) == 1)
        {
            return;
        }
        _parar.Cancel();
        _hiloFull.Join(2000);
        _hiloPersist.Join(2000);
        PersistNow();
        lock (_lock)
        {
            foreach (var c in _suscriptores)
            {
                c.Writer.TryComplete();
            }
            _suscriptores.Clear();
        }
        _guardado?.Dispose();
        _parar.Dispose();
    }
}
