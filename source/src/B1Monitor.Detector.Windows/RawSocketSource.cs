using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using B1Monitor.Detector.Core.Capture;

namespace B1Monitor.Detector.Windows;

/// <summary>
/// Captura pasiva con un raw socket IPv4 por IP local (<c>SIO_RCVALL</c>, necesita Administrador): bind a la IP, cabecera IP
/// incluida, búfer de 16 MiB, un hilo lector por socket que descarta lo que no toque un puerto vigilado. Una IP no asignada
/// a ninguna interfaz (WinError 10049) se ignora con un aviso; la captura sigue en las demás.
/// </summary>
public sealed class RawSocketSource : IPacketSource
{
    private const int RcvAllOn = 1;
    private const int ErrorDireccionNoDisponible = 10049;
    private const int MaxFallosSeguidos = 100;
    private static readonly TimeSpan PausaTrasFallo = TimeSpan.FromMilliseconds(50);
    private static readonly byte[] OpcionRcvAll = BitConverter.GetBytes(RcvAllOn);

    private readonly IReadOnlyList<string> _ips;
    private readonly List<Socket> _sockets = new();
    private readonly List<Thread> _hilos = new();
    private readonly List<string> _abiertos = new();
    private volatile bool _parar;

    public RawSocketSource(IEnumerable<string> ips) => _ips = ips.ToList();

    public IReadOnlyList<string> Sockets => _abiertos;

    public string? Aviso { get; private set; }

    public void Iniciar(Action<double, byte[]> alRecibir, Func<int, bool> puertoVigilado)
    {
        foreach (var ip in _ips)
        {
            try
            {
                var s = new Socket(AddressFamily.InterNetwork, SocketType.Raw, ProtocolType.IP);
                try
                {
                    s.Bind(new IPEndPoint(IPAddress.Parse(ip), 0));
                    s.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.HeaderIncluded, true);
                    s.ReceiveBufferSize = 16 * 1024 * 1024;
                    s.IOControl(IOControlCode.ReceiveAll, OpcionRcvAll, null);
                    s.ReceiveTimeout = 1000;
                }
                catch
                {
                    s.Dispose();
                    throw;
                }
                _sockets.Add(s);
                _abiertos.Add(ip);
                var hilo = new Thread(() => Leer(s, alRecibir, puertoVigilado)) { IsBackground = true, Name = "sniff-" + ip };
                _hilos.Add(hilo);
                hilo.Start();
            }
            catch (SocketException e) when (e.ErrorCode == ErrorDireccionNoDisponible)
            {
                Aviso = $"WARNING: ignoring {ip} (IP not assigned to any interface); capture continues on the others.";
            }
            catch (SocketException e)
            {
                Aviso = $"WARNING: could not open a raw socket on {ip}: {e.Message} (did you forget to run as Administrator?)";
            }
        }
    }

    private void Leer(Socket s, Action<double, byte[]> alRecibir, Func<int, bool> puertoVigilado)
    {
        var buf = new byte[65535];
        var fallosSeguidos = 0;
        while (!_parar)
        {
            int n;
            try
            {
                n = s.Receive(buf);
                fallosSeguidos = 0;
            }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.TimedOut)
            {
                continue;                // sin tráfico durante el tiempo de espera: normal
            }
            catch (SocketException e)
            {
                // un error que se repite no debe girar al 100 % de CPU: pausa breve y, si no remite, se para este lector
                if (++fallosSeguidos >= MaxFallosSeguidos)
                {
                    Aviso = $"WARNING: capture stopped ({Thread.CurrentThread.Name}): {e.Message} (persistent raw socket error).";
                    return;
                }
                Thread.Sleep(PausaTrasFallo);
                continue;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            if (n < 40 || buf[9] != 6)
            {
                continue;
            }
            var ihl = (buf[0] & 15) * 4;
            if (n < ihl + 4)
            {
                continue;
            }
            var sp = (buf[ihl] << 8) | buf[ihl + 1];
            var dp = (buf[ihl + 2] << 8) | buf[ihl + 3];
            if (puertoVigilado(sp) || puertoVigilado(dp))
            {
                alRecibir(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0, buf.AsSpan(0, n).ToArray());
            }
        }
    }

    public void Detener()
    {
        _parar = true;
        foreach (var s in _sockets)
        {
            try
            {
                s.Dispose();
            }
            catch (SocketException)
            {
                // ya cerrado
            }
        }
        foreach (var h in _hilos)
        {
            h.Join(TimeSpan.FromSeconds(3));
        }
        _sockets.Clear();
        _hilos.Clear();
    }

    public void Dispose() => Detener();

    /// <summary>IPv4 asignadas a este equipo (equivale a <c>gethostbyname_ex</c>).</summary>
    public static IEnumerable<string> IpsDelEquipo()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .SelectMany(i => i.GetIPProperties().UnicastAddresses)
                .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                .Select(a => a.Address.ToString())
                .ToList();
        }
        catch (NetworkInformationException)
        {
            return Array.Empty<string>();
        }
    }
}
