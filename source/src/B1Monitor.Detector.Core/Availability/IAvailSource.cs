using B1Monitor.Contracts;

namespace B1Monitor.Detector.Core.Availability;

/// <summary>Origen de la instantánea de disponibilidad que el pusher adjunta a cada lote.</summary>
public interface IAvailSource
{
    /// <summary><c>null</c> hasta el primer ciclo de sondeo; después, el último estado decidido.</summary>
    AvailSnapshot? Snapshot();
}
