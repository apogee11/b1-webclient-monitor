using System.Text.Json;

namespace B1Monitor.Detector.Core.Capture;

/// <summary>
/// Reproduce un fichero <c>*.packets.jsonl</c> (<c>{"t","hex"}</c> por línea) como si se estuviera capturando. Con
/// <c>rebasar</c>, el primer paquete lleva la hora actual y el resto conserva sus separaciones (para que el backend no
/// descarte por retención eventos con fechas antiguas). Sirve para pruebas y para la interoperabilidad con el backend.
/// </summary>
public sealed class ReplayPacketSource : IPacketSource
{
    private readonly string _ruta;
    private readonly bool _rebasar;
    private readonly double _velocidad;
    private CancellationTokenSource? _parada;
    private Task? _tarea;

    public ReplayPacketSource(string rutaPaquetes, bool rebasar = true, double velocidad = 1.0)
    {
        _ruta = rutaPaquetes;
        _rebasar = rebasar;
        _velocidad = velocidad <= 0 ? 1.0 : velocidad;
    }

    public IReadOnlyList<string> Sockets { get; } = new[] { "replay" };

    public string? Aviso => null;

    /// <summary>Se pone a <c>true</c> al entregar el último paquete.</summary>
    public bool Terminado { get; private set; }

    public void Iniciar(Action<double, byte[]> alRecibir, Func<int, bool> puertoVigilado)
    {
        _parada = new CancellationTokenSource();
        var ct = _parada.Token;
        _tarea = Task.Run(() =>
        {
            double? t0 = null;
            var inicio = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
            var reloj = System.Diagnostics.Stopwatch.StartNew();
            foreach (var linea in File.ReadLines(_ruta))
            {
                if (ct.IsCancellationRequested)
                {
                    return;
                }
                using var doc = JsonDocument.Parse(linea);
                var t = doc.RootElement.GetProperty("t").GetDouble();
                t0 ??= t;
                var relativo = (t - t0.Value) / _velocidad;
                var espera = relativo - reloj.Elapsed.TotalSeconds;
                if (espera > 0.001 && ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(espera)))
                {
                    return;
                }
                alRecibir(_rebasar ? inicio + relativo : t, Convert.FromHexString(doc.RootElement.GetProperty("hex").GetString()!));
            }
            Terminado = true;
        }, ct);
    }

    public void Detener()
    {
        _parada?.Cancel();
        try
        {
            _tarea?.Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
            // cancelación esperada
        }
    }

    public void Dispose()
    {
        Detener();
        _parada?.Dispose();
    }
}
