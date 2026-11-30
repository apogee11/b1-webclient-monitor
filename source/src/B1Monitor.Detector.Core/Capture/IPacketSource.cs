namespace B1Monitor.Detector.Core.Capture;

/// <summary>Fuente de paquetes IPv4 (con cabecera IP): raw sockets reales, reproducción de un fichero o un doble de pruebas.</summary>
public interface IPacketSource : IDisposable
{
    /// <summary>IPs (u orígenes) abiertos correctamente; se publica en <c>status.sockets</c>.</summary>
    IReadOnlyList<string> Sockets { get; }

    /// <summary>Último aviso o error de apertura (p. ej. «falta ejecutar como Administrador»), o <c>null</c>.</summary>
    string? Aviso { get; }

    /// <summary>
    /// Empieza a entregar paquetes: <paramref name="alRecibir"/> recibe (epoch en segundos, paquete). La fuente solo debe
    /// entregar los que tengan algún puerto de <paramref name="puertoVigilado"/>.
    /// </summary>
    void Iniciar(Action<double, byte[]> alRecibir, Func<int, bool> puertoVigilado);

    void Detener();
}
