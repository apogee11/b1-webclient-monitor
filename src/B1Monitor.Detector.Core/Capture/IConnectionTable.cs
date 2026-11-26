namespace B1Monitor.Detector.Core.Capture;

/// <summary>Resolución puerto -&gt; proceso y puertos en escucha (equivale a <c>procmap.ProcMap</c>).</summary>
public interface IConnectionTable
{
    void Refresh(bool forzar = false);

    bool IsListener(int puerto);

    /// <summary>Proceso dueño del extremo local ip:puerto: (etiqueta, pid) o (null, null) si no se pudo medir.</summary>
    (string? Etiqueta, int? Pid) Owner(string ip, int puerto);

    /// <summary>Puerto en escucha -&gt; pids que lo tienen abierto.</summary>
    IReadOnlyDictionary<int, IReadOnlySet<int>> Listeners { get; }

    /// <summary>Pid dueño de cada conexión local no-escucha (con repeticiones): sirve para contar conexiones por proceso.</summary>
    IReadOnlyCollection<int> ConnectionPids { get; }
}

/// <summary>Bytes de entrada/salida y respuestas observados por servicio (<c>svc_stats</c> del motor).</summary>
public interface IServiceCounters
{
    (long BytesIn, long BytesOut, long Responses) Get(string servicio);
}
