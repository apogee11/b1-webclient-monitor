using System.Runtime.InteropServices;
using B1Monitor.Detector.Core.Resources;

namespace B1Monitor.Detector.Windows;

/// <summary>Datos de procesos y del sistema vía kernel32 (solo lectura): Toolhelp32, GetProcessTimes, memoria, handles, E/S.</summary>
public sealed class ProcessApi : IProcessSnapshotProvider
{
    private const uint SnapProcess = 2;
    private const uint QueryInfoYVm = 0x1410;           // PROCESS_QUERY_INFORMATION | PROCESS_VM_READ
    private const uint QueryLimitada = 0x1000;          // PROCESS_QUERY_LIMITED_INFORMATION

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct ProcessEntry32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public UIntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FileTime
    {
        public uint Low;
        public uint High;

        public readonly long Valor => ((long)High << 32) | Low;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MemCounters
    {
        public uint cb;
        public uint PageFaultCount;
        public UIntPtr PeakWorkingSetSize;
        public UIntPtr WorkingSetSize;
        public UIntPtr QuotaPeakPagedPoolUsage;
        public UIntPtr QuotaPagedPoolUsage;
        public UIntPtr QuotaPeakNonPagedPoolUsage;
        public UIntPtr QuotaNonPagedPoolUsage;
        public UIntPtr PagefileUsage;
        public UIntPtr PeakPagefileUsage;
        public UIntPtr PrivateUsage;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MemStatus
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32FirstW(IntPtr snap, ref ProcessEntry32W entrada);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32NextW(IntPtr snap, ref ProcessEntry32W entrada);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint acceso, [MarshalAs(UnmanagedType.Bool)] bool heredar, uint pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr h);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(IntPtr h, out FileTime creacion, out FileTime salida, out FileTime kernel, out FileTime usuario);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool K32GetProcessMemoryInfo(IntPtr h, ref MemCounters contadores, uint cb);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessHandleCount(IntPtr h, out uint cuenta);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessIoCounters(IntPtr h, out IoCounters io);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out FileTime ocioso, out FileTime kernel, out FileTime usuario);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemStatus estado);

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(int clase, IntPtr buffer, int longitud, out int necesario);

    private const int SystemProcessInformation = 5;
    private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);

    /// <summary>
    /// Instantánea de contadores de TODOS los procesos vía <c>NtQuerySystemInformation(SystemProcessInformation)</c>: no exige ningún
    /// privilegio ni abrir el proceso (es lo que usa el Administrador de tareas sin elevar). Sirve cuando <c>OpenProcess</c> falla
    /// porque el detector corre como LOCAL SERVICE y el proceso es de otra cuenta (modo logs, sin Administrador).
    /// </summary>
    private Dictionary<int, ProcRead>? _nt;
    private long _ntTick = -1_000_000;

    private Dictionary<int, ProcRead>? InstantaneaNt()
    {
        if (_nt is not null && Environment.TickCount64 - _ntTick < 1500)
        {
            return _nt;
        }
        var tam = 1 << 20;
        while (true)
        {
            var buf = Marshal.AllocHGlobal(tam);
            try
            {
                var rc = NtQuerySystemInformation(SystemProcessInformation, buf, tam, out var necesario);
                if (rc == StatusInfoLengthMismatch)
                {
                    tam = Math.Max(tam * 2, necesario + (1 << 16));
                    continue;
                }
                if (rc < 0)
                {
                    return _nt;
                }
                _nt = AnalizarInstantanea(buf);
                _ntTick = Environment.TickCount64;
                return _nt;
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }
    }

    /// <summary>Contadores de un proceso por la instantánea del sistema, sin abrirlo (para comprobar que coincide con <see cref="Read"/>).</summary>
    public ProcRead? ReadSinAbrir(int pid) => InstantaneaNt() is { } nt && nt.TryGetValue(pid, out var r) ? r : null;

    /// <summary>Recorre la lista enlazada de SYSTEM_PROCESS_INFORMATION (x64). Offsets: ver winternl/ProcessHacker.</summary>
    internal static Dictionary<int, ProcRead> AnalizarInstantanea(IntPtr buf)
    {
        var res = new Dictionary<int, ProcRead>();
        var p = buf;
        while (true)
        {
            var siguiente = Marshal.ReadInt32(p, 0);
            var creado = Marshal.ReadInt64(p, 32);
            var usuario = Marshal.ReadInt64(p, 40);
            var kernel = Marshal.ReadInt64(p, 48);
            var pid = (int)Marshal.ReadInt64(p, 80);
            var handles = Marshal.ReadInt32(p, 96);
            var ws = Marshal.ReadInt64(p, 144);
            var priv = Marshal.ReadInt64(p, 200);
            var ior = Marshal.ReadInt64(p, 232);
            var iow = Marshal.ReadInt64(p, 240);
            res[pid] = new ProcRead(usuario + kernel, creado, ws, priv, handles, ior, iow);
            if (siguiente == 0)
            {
                return res;
            }
            p += siguiente;
        }
    }

    public int Ncpu => Math.Max(1, Environment.ProcessorCount);

    public Dictionary<int, ProcInfo> ListProcesses()
    {
        var salida = new Dictionary<int, ProcInfo>();
        var snap = CreateToolhelp32Snapshot(SnapProcess, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1))
        {
            return salida;
        }
        try
        {
            var pe = new ProcessEntry32W { dwSize = (uint)Marshal.SizeOf<ProcessEntry32W>(), szExeFile = "" };
            var ok = Process32FirstW(snap, ref pe);
            while (ok)
            {
                salida[(int)pe.th32ProcessID] = new ProcInfo((int)pe.th32ParentProcessID, (int)pe.cntThreads, pe.szExeFile);
                ok = Process32NextW(snap, ref pe);
            }
        }
        finally
        {
            CloseHandle(snap);
        }
        return salida;
    }

    public ProcRead? Read(int pid)
    {
        var h = OpenProcess(QueryInfoYVm, false, (uint)pid);
        if (h == IntPtr.Zero)
        {
            h = OpenProcess(QueryLimitada, false, (uint)pid);
        }
        if (h == IntPtr.Zero)
        {
            // sin permiso para abrirlo (detector sin Administrador): contadores de la instantánea del sistema, sin privilegios
            return InstantaneaNt() is { } nt && nt.TryGetValue(pid, out var leido) ? leido : null;
        }
        try
        {
            if (!GetProcessTimes(h, out var c, out _, out var k, out var u))
            {
                return null;
            }
            long ws = 0, priv = 0, handles = 0, ior = 0, iow = 0;
            var m = new MemCounters { cb = (uint)Marshal.SizeOf<MemCounters>() };
            if (K32GetProcessMemoryInfo(h, ref m, m.cb))
            {
                ws = (long)m.WorkingSetSize;
                priv = (long)m.PrivateUsage;
            }
            if (GetProcessHandleCount(h, out var n))
            {
                handles = n;
            }
            if (GetProcessIoCounters(h, out var io))
            {
                ior = (long)io.ReadTransferCount;
                iow = (long)io.WriteTransferCount;
            }
            return new ProcRead(k.Valor + u.Valor, c.Valor, ws, priv, handles, ior, iow);
        }
        finally
        {
            CloseHandle(h);
        }
    }

    public (long Idle, long Total) SystemTimes()
    {
        GetSystemTimes(out var i, out var k, out var u);
        return (i.Valor, k.Valor + u.Valor);
    }

    public (long Total, long Used) Memory()
    {
        var m = new MemStatus { dwLength = (uint)Marshal.SizeOf<MemStatus>() };
        GlobalMemoryStatusEx(ref m);
        return ((long)m.ullTotalPhys, (long)(m.ullTotalPhys - m.ullAvailPhys));
    }
}
