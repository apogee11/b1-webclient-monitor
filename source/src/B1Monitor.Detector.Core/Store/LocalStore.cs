using B1Monitor.Contracts;
using B1Monitor.Detector.Core.Capture;

namespace B1Monitor.Detector.Core.Store;

/// <summary>
/// Almacén local del detector: anillo en RAM (solo resúmenes) + <see cref="EventStore"/> para el detalle. Asigna ids
/// locales incrementales a lo que publican el motor, el observador del access log y el muestreador, y lo sirve por
/// cursor incremental (<c>GET /api/events</c>, <c>GET /api/resources</c>). Sin SSE, sin sesiones, sin correlación.
/// </summary>
public sealed class LocalStore : IEventSink
{
    public const int LeanWeight = 280;

    private readonly object _cerrojo = new();
    private readonly OrderedDictionary<long, Evento> _anillo = new();
    private readonly int _maxEvents;
    private readonly long _presupuesto;
    private readonly EventStore? _almacen;
    private readonly string? _carpetaGuardado;
    private readonly int _resHistoria;
    private readonly LinkedList<(long Seq, object? Carga)> _resHist = new();
    private long _siguienteId;
    private long _resSeq;
    private StreamWriter? _fichero;
    private string? _dia;
    private object? _stat;

    public long Total { get; private set; }

    public long Bytes { get; private set; }

    public int EnAnillo
    {
        get
        {
            lock (_cerrojo)
            {
                return _anillo.Count;
            }
        }
    }

    public LocalStore(int maxEvents, long presupuesto, string? carpetaGuardado, EventStore? almacen = null,
        int resHistoria = 200, long idInicial = 1)
    {
        _maxEvents = maxEvents;
        _presupuesto = presupuesto;
        _carpetaGuardado = string.IsNullOrEmpty(carpetaGuardado) ? null : carpetaGuardado;
        _almacen = almacen;
        _resHistoria = Math.Max(10, resHistoria <= 0 ? 200 : resHistoria);
        _siguienteId = Math.Max(1, idInicial);
    }

    public long NewId()
    {
        lock (_cerrojo)
        {
            return _siguienteId++;
        }
    }

    /// <summary>Ingesta un evento (id ya asignado por <see cref="NewId"/>): sube <c>rev</c>, lo persiste y lo anota en el anillo.</summary>
    public void Publish(Evento ev)
    {
        lock (_cerrojo)
        {
            ev["rev"] = (ev.Entero("rev") ?? 0) + 1;
            var id = ev.Entero("id") ?? throw new ArgumentException("The event has no id.", nameof(ev));
            if (_almacen is not null)
            {
                try
                {
                    _almacen.Put(ev);
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    // el detalle es de ayuda: un fallo del almacén no tumba la captura (igual que en Python)
                }
            }

            var lean = ev.Resumen();
            if (!_anillo.ContainsKey(id))
            {
                Total++;
                Bytes += LeanWeight;
            }
            _anillo[id] = lean;
            while (_anillo.Count > _maxEvents || Bytes > _presupuesto)
            {
                _anillo.RemoveAt(0);
                Bytes -= LeanWeight;
            }

            if (_carpetaGuardado is not null && ev.State is "done" or "closed" or "aborted" or "msg")
            {
                Guardar(ev);
            }
        }
    }

    /// <summary>Auxiliares: muestras de recursos (<c>"res"</c>) y estado del motor (<c>"stat"</c>); lo demás no tiene consumidor.</summary>
    public void Broadcast(string tipo, object? carga)
    {
        lock (_cerrojo)
        {
            if (tipo == "res")
            {
                _resHist.AddLast((++_resSeq, carga));
                while (_resHist.Count > _resHistoria)
                {
                    _resHist.RemoveFirst();
                }
            }
            else if (tipo == "stat")
            {
                _stat = carga;
            }
        }
    }

    /// <summary>Filas resumidas con id &gt; cursor, en orden de id. -&gt; (cursor nuevo, filas).</summary>
    public (long Cursor, List<List<object?>> Filas) EventsSince(long cursor, int limit = 500)
    {
        var lim = Math.Clamp(limit == 0 ? 500 : limit, 1, 5000);
        lock (_cerrojo)
        {
            var filas = new List<List<object?>>();
            foreach (var (id, lean) in _anillo)
            {
                if (id > cursor)
                {
                    filas.Add(lean.FilaResumen());
                    if (filas.Count >= lim)
                    {
                        break;
                    }
                }
            }
            var nuevo = filas.Count > 0 ? Convert.ToInt64(filas[^1][0], System.Globalization.CultureInfo.InvariantCulture) : cursor;
            return (nuevo, filas);
        }
    }

    /// <summary>Muestras de recursos con seq &gt; cursor. -&gt; (cursor nuevo, muestras).</summary>
    public (long Cursor, List<object?> Muestras) ResourcesSince(long cursor, int limit = 200)
    {
        var lim = Math.Clamp(limit == 0 ? 200 : limit, 1, 2000);
        lock (_cerrojo)
        {
            var items = _resHist.Where(x => x.Seq > cursor).Take(lim).ToList();
            var nuevo = items.Count > 0 ? items[^1].Seq : cursor;
            return (nuevo, items.Select(x => x.Carga).ToList());
        }
    }

    /// <summary>Detalle completo: SQLite primero; si no, lo que quede en el anillo.</summary>
    public Evento? Get(long id)
    {
        if (_almacen is not null)
        {
            try
            {
                var ev = _almacen.Get(id);
                if (ev is not null)
                {
                    return ev;
                }
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                // se cae al anillo
            }
        }
        lock (_cerrojo)
        {
            return _anillo.TryGetValue(id, out var lean) ? lean.SinInternos() : null;
        }
    }

    public List<Evento> ExportAll(int limit = 4000)
    {
        if (_almacen is not null)
        {
            try
            {
                return _almacen.ExportRecent(limit);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                // se cae al anillo
            }
        }
        lock (_cerrojo)
        {
            return _anillo.Values.TakeLast(Math.Max(1, limit)).Select(e => e.SinInternos()).ToList();
        }
    }

    public object? LastStat
    {
        get
        {
            lock (_cerrojo)
            {
                return _stat;
            }
        }
    }

    public void Clear()
    {
        lock (_cerrojo)
        {
            _anillo.Clear();
            Bytes = 0;
            _resHist.Clear();
            _stat = null;
            try
            {
                _almacen?.Clear();
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                // ídem
            }
        }
    }

    /// <summary>Cierra el fichero de guardado diario (si lo hay).</summary>
    public void Cerrar()
    {
        lock (_cerrojo)
        {
            _fichero?.Dispose();
            _fichero = null;
        }
    }

    private void Guardar(Evento ev)
    {
        try
        {
            var dia = DateTime.Now.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            if (dia != _dia)
            {
                _fichero?.Dispose();
                Directory.CreateDirectory(_carpetaGuardado!);
                _fichero = new StreamWriter(new FileStream(Path.Combine(_carpetaGuardado!, dia + ".jsonl"), FileMode.Append,
                    FileAccess.Write, FileShare.ReadWrite), new System.Text.UTF8Encoding(false));
                _dia = dia;
            }
            _fichero!.Write(System.Text.Encoding.UTF8.GetString(JsonContrato.Serializar(ev.SinInternos())));
            _fichero.Write('\n');
            _fichero.Flush();
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // guardar es opcional (--save): un fallo de disco no detiene la captura
        }
    }
}
