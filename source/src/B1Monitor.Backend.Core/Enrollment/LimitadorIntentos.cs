namespace B1Monitor.Backend.Core.Enrollment;

/// <summary>
/// Límite de intentos fallidos de alta (ADR 0006): 5 por IP y minuto y 30 globales en 10 minutos. Al superarlo, el
/// servidor responde 429 con <c>Retry-After</c>. Solo cuentan los fallos; un alta correcta no consume intentos.
/// </summary>
public sealed class LimitadorIntentos
{
    public const int FallosPorIp = 5;
    public static readonly TimeSpan VentanaIp = TimeSpan.FromMinutes(1);
    public const int FallosGlobales = 30;
    public static readonly TimeSpan VentanaGlobal = TimeSpan.FromMinutes(10);

    private readonly object _lock = new();
    private readonly Dictionary<string, Queue<double>> _porIp = new(StringComparer.Ordinal);
    private readonly Queue<double> _global = new();
    private readonly Func<double> _reloj;

    public LimitadorIntentos(Func<double>? reloj = null) =>
        _reloj = reloj ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0);

    /// <summary>Segundos que debe esperar la IP si está bloqueada; null si puede intentar.</summary>
    public int? Bloqueo(string ip)
    {
        lock (_lock)
        {
            var ahora = _reloj();
            Purgar(_global, ahora - VentanaGlobal.TotalSeconds);
            double espera = 0;
            if (_porIp.TryGetValue(ip, out var q))
            {
                Purgar(q, ahora - VentanaIp.TotalSeconds);
                if (q.Count >= FallosPorIp)
                {
                    espera = q.Peek() + VentanaIp.TotalSeconds - ahora;
                }
                else if (q.Count == 0)
                {
                    _porIp.Remove(ip);
                }
            }
            if (_global.Count >= FallosGlobales)
            {
                espera = Math.Max(espera, _global.Peek() + VentanaGlobal.TotalSeconds - ahora);
            }
            return espera > 0 ? (int)Math.Ceiling(espera) : null;
        }
    }

    public void RegistrarFallo(string ip)
    {
        lock (_lock)
        {
            var ahora = _reloj();
            if (!_porIp.TryGetValue(ip, out var q))
            {
                _porIp[ip] = q = new Queue<double>();
            }
            q.Enqueue(ahora);
            _global.Enqueue(ahora);
        }
    }

    private static void Purgar(Queue<double> q, double limite)
    {
        while (q.Count > 0 && q.Peek() <= limite)
        {
            q.Dequeue();
        }
    }
}
