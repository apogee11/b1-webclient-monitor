using System.Net;
using System.Net.Sockets;

namespace B1Monitor.Detector.Tests.Support;

/// <summary>Reserva puertos de prueba en el rango 18900-18999 (nunca 8898/8899/8901/443 ni puertos de SAP).</summary>
public static class PuertosLibres
{
    private static int _siguiente = 18900;
    private static readonly object Cerrojo = new();

    public static int Obtener()
    {
        lock (Cerrojo)
        {
            for (var i = 0; i < 99; i++)
            {
                var p = _siguiente++;
                if (_siguiente > 18999)
                {
                    _siguiente = 18900;
                }
                try
                {
                    using var l = new TcpListener(IPAddress.Loopback, p);
                    l.Start();
                    return p;
                }
                catch (SocketException)
                {
                    // ocupado: probar el siguiente
                }
            }
        }
        throw new InvalidOperationException("Sin puertos libres en 18900-18999.");
    }
}
