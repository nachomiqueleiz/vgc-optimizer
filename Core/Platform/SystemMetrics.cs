using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security.Principal;

namespace WinForge.Core.Platform;

/// <summary>Métricas ligeras del sistema para el panel (CPU, disco, tiempo encendido) y comprobación de elevación.</summary>
public sealed class SystemMetrics
{
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out FILETIME idle, out FILETIME kernel, out FILETIME user);

    private ulong _lastIdle;
    private ulong _lastTotal;
    private bool _primed;

    private static ulong ToUInt64(FILETIME ft) => ((ulong)(uint)ft.dwHighDateTime << 32) | (uint)ft.dwLowDateTime;

    /// <summary>Uso de CPU global (0–100) desde la última llamada. La primera llamada devuelve 0.</summary>
    public double SampleCpuPercent()
    {
        if (!GetSystemTimes(out var idleTime, out var kernelTime, out var userTime))
            return 0;

        var idle = ToUInt64(idleTime);
        var total = ToUInt64(kernelTime) + ToUInt64(userTime); // el tiempo de kernel incluye el idle

        var percent = 0.0;
        if (_primed && total > _lastTotal)
        {
            var totalDelta = total - _lastTotal;
            var idleDelta = idle - _lastIdle;
            percent = Math.Clamp((totalDelta - idleDelta) * 100.0 / totalDelta, 0, 100);
        }

        _lastIdle = idle;
        _lastTotal = total;
        _primed = true;
        return percent;
    }

    /// <summary>Uso (%) y espacio libre/total (bytes) de la unidad del sistema.</summary>
    public static (double UsedPercent, ulong FreeBytes, ulong TotalBytes) GetSystemDisk()
    {
        try
        {
            var root = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
            var drive = new DriveInfo(root);
            var total = (ulong)drive.TotalSize;
            var free = (ulong)drive.AvailableFreeSpace;
            var used = total == 0 ? 0 : (total - free) * 100.0 / total;
            return (used, free, total);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (0, 0, 0);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte AcLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);

    /// <summary>true si el equipo tiene batería (portátil o tableta): se usa para recomendar perfiles que cuidan la batería.</summary>
    public static bool IsLaptop => GetSystemPowerStatus(out var status) && status.BatteryFlag != 128 && status.BatteryFlag != 255;

    public static TimeSpan Uptime => TimeSpan.FromMilliseconds(Environment.TickCount64);

    public static bool IsElevated
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }
}
