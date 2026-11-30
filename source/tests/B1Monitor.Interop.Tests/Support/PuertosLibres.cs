using System.Net;
using System.Net.Sockets;

namespace B1Monitor.Detector.Tests.Support;

/// <summary>
/// Sustituye a <c>PuertosLibres</c> de Detector.Tests (mismo nombre y espacio de nombres, para que los ficheros enlazados lo
/// encuentren) pero reserva puertos en 18460-18499 (nunca 8898/8899/8901/443 ni los de SAP).
/// </summary>
public static class PuertosLibres
{
    private static int _siguiente = 18460;
    private static readonly object Cerrojo = new();

    public static int Obtener()
    {
        lock (Cerrojo)
        {
            for (var i = 0; i < 40; i++)
            {
                var p = _siguiente++;
                if (_siguiente > 18499)
                {
                    _siguiente = 18460;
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
        throw new InvalidOperationException("Sin puertos libres en 18460-18499.");
    }
}
