namespace B1Monitor.Backend.Core.Store;

/// <summary>
/// Purga continua de la SQLite central (<c>PurgeThread</c> de server.py): cada <c>purge_interval_seconds</c> (mínimo 5 s) o
/// al instante con <see cref="Solicitar"/> borra lo anterior a <c>ahora - retención</c> en trozos cediendo el lock, así la
/// ingesta no se para. Las lecturas ya recortan al suelo de retención: el borrado físico va detrás.
/// </summary>
public sealed class PurgadorHilo : IDisposable
{
    /// <summary>Intervalo mínimo entre purgas automáticas, en segundos.</summary>
    public const double IntervaloMinimoS = 5.0;

    /// <summary>Tope del intervalo (un ajuste enorme no debe desbordar <see cref="TimeSpan"/> ni parar el servicio).</summary>
    public const double IntervaloMaximoS = 7 * 86400.0;

    private readonly EventStore _almacen;
    private readonly Func<double> _intervaloS;
    private readonly Func<long> _maxDbMb;
    private readonly Action<string> _log;
    private readonly AutoResetEvent _despertar = new(false);
    private readonly Thread _hilo;
    private volatile bool _parar;
    private string _motivo = "auto";

    /// <param name="almacen">Almacén a purgar.</param>
    /// <param name="intervaloS">Proveedor de <c>purge_interval_seconds</c> (se lee en cada vuelta).</param>
    /// <param name="maxDbMb">Proveedor de <c>max_db_mb</c> (se aplica al almacén antes de cada purga).</param>
    /// <param name="log">Salida de mensajes (por defecto, la consola).</param>
    public PurgadorHilo(EventStore almacen, Func<double> intervaloS, Func<long> maxDbMb, Action<string>? log = null)
    {
        _almacen = almacen;
        _intervaloS = intervaloS;
        _maxDbMb = maxDbMb;
        _log = log ?? Console.Error.WriteLine;
        _hilo = new Thread(Bucle) { Name = "purge-thread", IsBackground = true };
        _hilo.Start();
    }

    /// <summary>Atajo con los ajustes del backend.</summary>
    public PurgadorHilo(EventStore almacen, Settings ajustes, Action<string>? log = null)
        : this(almacen, () => ajustes.PurgeIntervalSeconds, () => ajustes.MaxDbMb, log)
    {
    }

    /// <summary>
    /// Pide una purga inmediata. Con un motivo distinto de <c>auto</c> (p. ej. <c>retention_lowered</c>) el estado de la
    /// purga pasa ya a <c>running</c> con el corte actual, para que la UI lo vea antes de que arranque el borrado.
    /// </summary>
    public void Solicitar(string motivo = "requested")
    {
        if (motivo != "auto")
        {
            _almacen.FijarPurga("running", 0, _almacen.RetentionFloor(), motivo);
        }
        Volatile.Write(ref _motivo, motivo);
        _despertar.Set();
    }

    private void Bucle()
    {
        while (!_parar)
        {
            double intervalo;
            try
            {
                intervalo = Math.Clamp(_intervaloS(), IntervaloMinimoS, IntervaloMaximoS);
            }
            catch (Exception)
            {
                intervalo = 60;
            }
            var disparado = _despertar.WaitOne(TimeSpan.FromSeconds(intervalo));
            if (_parar)
            {
                return;
            }
            var motivo = "auto";
            if (disparado)
            {
                var pedido = Interlocked.Exchange(ref _motivo, "auto");
                motivo = string.IsNullOrEmpty(pedido) ? "requested" : pedido;
            }
            try
            {
                _almacen.MaxDbMb = (int)Math.Clamp(_maxDbMb(), 0, int.MaxValue);
                var n = _almacen.PurgeRun(motivo);
                if (n > 0)
                {
                    _log($"purga ({motivo}): {n} events older than the retention floor");
                }
            }
            catch (Exception ex)
            {
                if (_parar)
                {
                    return;
                }
                try
                {
                    _almacen.FijarPurga("idle", 0, null, null);
                }
                catch (Exception)
                {
                    // el almacén puede estar cerrándose
                }
                _log($"purga: error {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    /// <summary>Para el hilo (espera a que acabe el trozo en curso) y no deja procesos vivos.</summary>
    public void Detener()
    {
        _parar = true;
        _despertar.Set();
        if (Thread.CurrentThread != _hilo)
        {
            _hilo.Join(TimeSpan.FromSeconds(30));
        }
    }

    public void Dispose() => Detener();
}
