using System.Runtime.InteropServices;

namespace WinForge.Core.GameMode;

/// <summary>
/// Prioridad de disco (I/O) de un proceso, la misma que ve el Monitor de recursos. 0 muy baja, 1 baja, 2 normal, 3 alta.
/// Subir la prioridad a «alta» necesita permisos de Administrador; sin ellos simplemente no se cambia.
/// </summary>
public static class IoPriority
{
    private const int ProcessIoPriorityClass = 33;
    private const uint ProcessSetInformation = 0x0200;
    private const uint ProcessQueryInformation = 0x0400;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("ntdll.dll")]
    private static extern int NtSetInformationProcess(IntPtr process, int informationClass, ref int value, int length);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr process, int informationClass, out int value, int length, out int returned);

    public static int? Get(int pid)
    {
        var handle = OpenProcess(ProcessQueryInformation, false, pid);
        if (handle == IntPtr.Zero)
            return null;

        try
        {
            return NtQueryInformationProcess(handle, ProcessIoPriorityClass, out var value, sizeof(int), out _) == 0 ? value : null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    public static bool TrySet(int pid, int priority)
    {
        var handle = OpenProcess(ProcessSetInformation, false, pid);
        if (handle == IntPtr.Zero)
            return false;

        try
        {
            return NtSetInformationProcess(handle, ProcessIoPriorityClass, ref priority, sizeof(int)) == 0;
        }
        finally
        {
            CloseHandle(handle);
        }
    }
}
