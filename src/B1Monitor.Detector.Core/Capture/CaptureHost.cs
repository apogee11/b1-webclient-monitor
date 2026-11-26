using System.Threading.Channels;
using B1Monitor.Detector.Core.Store;

namespace B1Monitor.Detector.Core.Capture;

/// <summary>
/// Une una fuente de paquetes con el motor: cola acotada con contador de descartes, un hilo consumidor (refresca la tabla de
/// procesos cada 2 s de tiempo de captura) y un hilo de mantenimiento a 1 s que difunde el estado.
/// </summary>
public sealed class CaptureHost : IDisposable
{
    private readonly FlowEngine _motor;
    private readonly IPacketSource _fuente;
    private readonly IConnectionTable _procesos;
    private readonly Channel<(double Ts, byte[] Paquete)> _cola;
    private readonly CancellationTokenSource _parada = new();
    private Task? _consumidor;
    private Task? _mantenimiento;
    private long _descartados;

    public CaptureHost(FlowEngine motor, IPacketSource fuente, IConnectionTable procesos, int capacidadCola = 200_000)
    {
        _motor = motor;
        _fuente = fuente;
        _procesos = procesos;
        _cola = Channel.CreateBounded<(double, byte[])>(new BoundedChannelOptions(capacidadCola)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
        });
    }

    public long Descartados => Interlocked.Read(ref _descartados);

    public int EnCola => _cola.Reader.Count;

    private void Encolar(double ts, byte[] paquete)
    {
        if (!_cola.Writer.TryWrite((ts, paquete)))
        {
            Interlocked.Increment(ref _descartados);
        }
    }

    public void Iniciar()
    {
        var vigilados = _motor.PuertosVigilados;
        _fuente.Iniciar(Encolar, vigilados.Contains);
        _motor.Sockets.Clear();
        _motor.Sockets.AddRange(_fuente.Sockets);
        if (_fuente.Aviso is { } aviso)
        {
            _motor.UltimoError = aviso;
        }
        var ct = _parada.Token;
        _consumidor = Task.Factory.StartNew(() => Consumir(ct), ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        _mantenimiento = Task.Factory.StartNew(() => Mantener(ct), ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    private void Consumir(CancellationToken ct)
    {
        double ultimoRefresco = 0;
        try
        {
            while (_cola.Reader.WaitToReadAsync(ct).AsTask().GetAwaiter().GetResult())
            {
                while (_cola.Reader.TryRead(out var item))
                {
                    _motor.Packet(item.Ts, item.Paquete);
                    if (item.Ts - ultimoRefresco > 2)
                    {
                        ultimoRefresco = item.Ts;
                        RefrescarProcesos();
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // parada normal
        }
    }

    /// <summary>Un fallo al leer la tabla de procesos (p. ej. la API del sistema) no debe matar la captura: se anota y se sigue.</summary>
    private void RefrescarProcesos()
    {
        try
        {
            _procesos.Refresh(true);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            _motor.UltimoError = "Could not refresh the process table: " + e.Message;
        }
    }

    private void Mantener(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            if (ct.WaitHandle.WaitOne(1000))
            {
                return;
            }
            try
            {
                _motor.Housekeeping(_motor.Reloj());
                var estado = _motor.Status();
                estado["queue"] = (long)EnCola;
                estado["dropped"] = Descartados;
                _motor.Destino.Broadcast("stat", estado);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                _motor.UltimoError = "Capture maintenance failed: " + e.Message;
            }
        }
    }

    /// <summary>Estado completo para <c>GET /api/status</c>: motor + cola + datos del almacén local.</summary>
    public Dictionary<string, object?> Status(LocalStore almacen)
    {
        var s = _motor.Status();
        s["queue"] = (long)EnCola;
        s["dropped"] = Descartados;
        s["stored"] = (long)almacen.EnAnillo;
        s["total_events"] = almacen.Total;
        s["ring_mb"] = Resources.PyMath.Round(almacen.Bytes / 1048576.0, 1);
        return s;
    }

    public void Detener()
    {
        _fuente.Detener();
        _parada.Cancel();
        try
        {
            Task.WaitAll(new[] { _consumidor, _mantenimiento }.OfType<Task>().ToArray(), TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
            // cancelación esperada
        }
    }

    public void Dispose()
    {
        Detener();
        _fuente.Dispose();
        _parada.Dispose();
    }
}
