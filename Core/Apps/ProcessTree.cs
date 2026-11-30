using System.Runtime.InteropServices;

namespace WinForge.Core.Apps;

/// <summary>
/// Sigue a un programa y a todo lo que lanza (hijos, nietos…), aunque el original ya haya terminado. Sirve para saber cuándo
/// un desinstalador se ha cerrado del todo: muchos se copian a una carpeta temporal, lanzan esa copia y se cierran.
/// </summary>
public sealed class ProcessTree
{
    private const uint SnapProcess = 0x2;
    private static readonly IntPtr InvalidHandle = new(-1);

    private readonly HashSet<uint> _known = new();

    public ProcessTree(int rootPid) => _known.Add((uint)rootPid);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public IntPtr DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int PriorityClassBase;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string ExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32FirstW(IntPtr snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32NextW(IntPtr snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);

    /// <summary>Actualiza el árbol y dice si queda algún proceso suyo en marcha.</summary>
    public bool AnyAlive()
    {
        var snapshot = CreateToolhelp32Snapshot(SnapProcess, 0);
        if (snapshot == InvalidHandle || snapshot == IntPtr.Zero)
            return true; // si no se puede comprobar, se asume que sigue (no se da por cancelado sin estar seguro)

        try
        {
            var entries = new List<(uint Pid, uint Parent)>();
            var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
            for (var ok = Process32FirstW(snapshot, ref entry); ok; ok = Process32NextW(snapshot, ref entry))
                entries.Add((entry.ProcessId, entry.ParentProcessId));

            // Todo proceso cuyo padre ya es del árbol entra en el árbol (se repite hasta que no entre ninguno más).
            bool added;
            do
            {
                added = false;
                foreach (var (pid, parent) in entries)
                {
                    if (pid != 0 && _known.Contains(parent) && _known.Add(pid))
                        added = true;
                }
            }
            while (added);

            return entries.Any(e => _known.Contains(e.Pid));
        }
        finally
        {
            CloseHandle(snapshot);
        }
    }
}
