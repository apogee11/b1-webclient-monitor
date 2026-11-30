using B1Monitor.Contracts;

namespace B1Monitor.Detector.Core.Capture;

/// <summary>
/// Destino de lo que produce el motor de captura, el observador del access log y el muestreador
/// (equivale al <c>hub</c> que reciben en Python: <c>new_id</c>, <c>publish</c>, <c>broadcast</c>).
/// </summary>
public interface IEventSink
{
    /// <summary>Siguiente id local (monótono, también entre reinicios).</summary>
    long NewId();

    /// <summary>Publica un evento nuevo o una actualización del mismo <c>id</c> (el motor sigue mutando el objeto).</summary>
    void Publish(Evento evento);

    /// <summary>Auxiliares: <c>"res"</c> (<see cref="MuestraRecursos"/>), <c>"stat"</c> (estado del motor), <c>"wsclose"</c>...</summary>
    void Broadcast(string tipo, object? carga);
}
