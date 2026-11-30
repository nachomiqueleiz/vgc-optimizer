using System.Runtime.InteropServices;

namespace WinForge.Core.Memory;

/// <summary>Comandos de SystemMemoryListInformation (ntdll). Valores de SYSTEM_MEMORY_LIST_COMMAND.</summary>
internal enum MemoryListCommand
{
    CaptureAccessedBits = 0,
    CaptureAndResetAccessedBits = 1,
    EmptyWorkingSets = 2,
    FlushModifiedList = 3,
    PurgeStandbyList = 4,
    PurgeLowPriorityStandbyList = 5,
}

/// <summary>Declaraciones P/Invoke (ntdll, psapi, kernel32, advapi32, user32) usadas por el motor de RAM.</summary>
internal static class MemoryNative
{
    /// <summary>SYSTEM_INFORMATION_CLASS.SystemMemoryListInformation</summary>
    public const int SystemMemoryListInformation = 80;

    public const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);
    public const int StatusPrivilegeNotHeld = unchecked((int)0xC0000061);

    public const uint ProcessSetQuota = 0x0100;
    public const uint ProcessQueryInformation = 0x0400;

    public const string SeProfileSingleProcessPrivilege = "SeProfileSingleProcessPrivilege";
    public const string SeIncreaseQuotaPrivilege = "SeIncreaseQuotaPrivilege";
    public const string SeDebugPrivilege = "SeDebugPrivilege";

    private const uint TokenAdjustPrivileges = 0x0020;
    private const uint TokenQuery = 0x0008;
    private const uint SePrivilegeEnabled = 0x00000002;
    private const int ErrorNotAllAssigned = 1300;

    // ---------------------------------------------------------------- ntdll

    [DllImport("ntdll.dll")]
    public static extern int NtSetSystemInformation(int systemInformationClass, ref int systemInformation, int systemInformationLength);

    [DllImport("ntdll.dll")]
    public static extern int NtQuerySystemInformation(int systemInformationClass, IntPtr systemInformation, int systemInformationLength, out int returnLength);

    // ---------------------------------------------------------------- psapi

    [DllImport("psapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool EmptyWorkingSet(IntPtr hProcess);

    // ------------------------------------------------------------- kernel32

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll")]
    public static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    /// <summary>Con min = max = (SIZE_T)-1 vacía la caché de archivos del sistema. Requiere SeIncreaseQuotaPrivilege.</summary>
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetSystemFileCacheSize(IntPtr minimumFileCacheSize, IntPtr maximumFileCacheSize, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    public struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    // ------------------------------------------------------------- advapi32

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LookupPrivilegeValue(string? systemName, string name, out Luid luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AdjustTokenPrivileges(IntPtr tokenHandle, [MarshalAs(UnmanagedType.Bool)] bool disableAllPrivileges,
        ref TokenPrivileges newState, int bufferLength, IntPtr previousState, IntPtr returnLength);

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenPrivileges
    {
        public uint PrivilegeCount;
        public Luid Luid;
        public uint Attributes;
    }

    // --------------------------------------------------------------- user32

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    // -------------------------------------------------------------- helpers

    /// <summary>
    /// Ser administrador no basta: los privilegios están en el token pero DESACTIVADOS.
    /// Hay que habilitarlos explícitamente antes de llamar a NtSetSystemInformation / abrir procesos de SYSTEM.
    /// </summary>
    public static bool EnablePrivilege(string privilegeName)
    {
        if (!OpenProcessToken(GetCurrentProcess(), TokenAdjustPrivileges | TokenQuery, out var token))
            return false;

        try
        {
            if (!LookupPrivilegeValue(null, privilegeName, out var luid))
                return false;

            var state = new TokenPrivileges { PrivilegeCount = 1, Luid = luid, Attributes = SePrivilegeEnabled };
            if (!AdjustTokenPrivileges(token, false, ref state, 0, IntPtr.Zero, IntPtr.Zero))
                return false;

            // AdjustTokenPrivileges devuelve true aunque no asigne el privilegio: hay que mirar el último error.
            return Marshal.GetLastWin32Error() != ErrorNotAllAssigned;
        }
        finally
        {
            CloseHandle(token);
        }
    }

    /// <summary>PID del proceso dueño de la ventana en primer plano (0 si no hay).</summary>
    public static int GetForegroundProcessId()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero)
            return 0;

        GetWindowThreadProcessId(hwnd, out var pid);
        return (int)pid;
    }
}
