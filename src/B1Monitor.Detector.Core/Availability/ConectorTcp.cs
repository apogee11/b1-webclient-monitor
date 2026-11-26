using System.Net.Sockets;

namespace B1Monitor.Detector.Core.Availability;

/// <summary><c>connect()</c> TCP corto a un destino remoto: se cierra sin enviar ningún dato.</summary>
public sealed class ConectorTcp : IRemoteConnector
{
    public bool Conectar(string host, int puerto, TimeSpan espera)
    {
        using var cliente = new TcpClient();
        try
        {
            using var limite = new CancellationTokenSource(espera);
            cliente.ConnectAsync(host, puerto, limite.Token).AsTask().GetAwaiter().GetResult();
            return cliente.Connected;
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException or ObjectDisposedException)
        {
            return false;
        }
    }
}
