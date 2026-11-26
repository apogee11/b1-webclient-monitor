using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using B1Monitor.Detector.Core.Availability;
using B1Monitor.Detector.Core.Processes;

namespace B1Monitor.Detector.Windows;

/// <summary>Fila de <c>MIB_TCPTABLE_OWNER_PID</c>: 6 DWORD (24 bytes). Los puertos están en orden de red en los 16 bits bajos.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct MibTcpRowOwnerPid
{
    public uint State;
    public uint LocalAddr;
    public uint LocalPort;
    public uint RemoteAddr;
    public uint RemotePort;
    public uint OwningPid;
}

/// <summary>
/// Tabla TCP del sistema (<c>GetExtendedTcpTable</c>, solo IPv4) y nombre del ejecutable de un pid
/// (<c>OpenProcess(0x1000)</c> + <c>QueryFullProcessImageNameW</c>). Implementa también la tabla de escucha de la sonda.
/// </summary>
public sealed class IpHelper : ITablaTcpSistema, IListenTable
{
    private const int AfInet = 2;
    private const int TcpTableOwnerPidAll = 5;
    private const int Escucha = 2;
    private const uint ProcessQueryLimitedInformation = 0x1000;

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(IntPtr tabla, ref int tamano, [MarshalAs(UnmanagedType.Bool)] bool ordenar,
        int af, int clase, uint reservado);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint acceso, [MarshalAs(UnmanagedType.Bool)] bool heredar, uint pid);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(IntPtr proceso, uint flags, char[] nombre, ref uint tamano);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr h);

    public List<FilaTcp> LeerTabla()
    {
        var tamano = 0;
        GetExtendedTcpTable(IntPtr.Zero, ref tamano, false, AfInet, TcpTableOwnerPidAll, 0);
        for (var intento = 0; intento < 4; intento++)
        {
            var buf = Marshal.AllocHGlobal(tamano + 4096);
            try
            {
                var t = tamano + 4096;
                var rc = GetExtendedTcpTable(buf, ref t, false, AfInet, TcpTableOwnerPidAll, 0);
                if (rc == 0)
                {
                    var bytes = new byte[t];
                    Marshal.Copy(buf, bytes, 0, t);
                    return ParsearTabla(bytes);
                }
                tamano = t;            // la tabla creció entre las dos llamadas: reintentar con el tamaño nuevo
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }
        return new List<FilaTcp>();
    }

    /// <summary>Interpreta un búfer <c>MIB_TCPTABLE_OWNER_PID</c> (DWORD con el número de filas y después las filas).</summary>
    public static List<FilaTcp> ParsearTabla(ReadOnlySpan<byte> bytes)
    {
        var salida = new List<FilaTcp>();
        if (bytes.Length < 4)
        {
            return salida;
        }
        var n = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        var tam = Marshal.SizeOf<MibTcpRowOwnerPid>();
        for (var i = 0; i < n && 4 + ((i + 1) * tam) <= bytes.Length; i++)
        {
            var f = bytes.Slice(4 + (i * tam), tam);
            var estado = (int)BinaryPrimitives.ReadUInt32LittleEndian(f);
            var la = BinaryPrimitives.ReadUInt32LittleEndian(f[4..]);
            var lp = BinaryPrimitives.ReadUInt32LittleEndian(f[8..]);
            var ra = BinaryPrimitives.ReadUInt32LittleEndian(f[12..]);
            var rp = BinaryPrimitives.ReadUInt32LittleEndian(f[16..]);
            var pid = (int)BinaryPrimitives.ReadUInt32LittleEndian(f[20..]);
            salida.Add(new FilaTcp(estado, IpDeDword(la), Puerto(lp), IpDeDword(ra), Puerto(rp), pid));
        }
        return salida;
    }

    /// <summary>Los DWORD de dirección vienen con el primer octeto en el byte menos significativo.</summary>
    private static string IpDeDword(uint v) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{v & 255}.{(v >> 8) & 255}.{(v >> 16) & 255}.{v >> 24}");

    /// <summary>El puerto está en los 16 bits bajos y en orden de red: se intercambian los dos bytes (<c>ntohs</c>).</summary>
    private static int Puerto(uint v) => (int)(((v & 0xFF) << 8) | ((v >> 8) & 0xFF));

    public string? NombreEjecutable(int pid)
    {
        var h = OpenProcess(ProcessQueryLimitedInformation, false, (uint)pid);
        if (h == IntPtr.Zero)
        {
            return null;
        }
        try
        {
            var buf = new char[520];
            var n = (uint)buf.Length;
            return QueryFullProcessImageNameW(h, 0, buf, ref n) ? Path.GetFileName(new string(buf, 0, (int)n)) : null;
        }
        finally
        {
            CloseHandle(h);
        }
    }

    public HashSet<int>? PuertosEnEscucha()
    {
        try
        {
            return LeerTabla().Where(f => f.Estado == Escucha).Select(f => f.PuertoLocal).ToHashSet();
        }
        catch (Win32Exception)
        {
            return null;
        }
    }
}
