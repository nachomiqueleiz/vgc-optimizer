using System.Runtime.InteropServices;

namespace WinForge.Core.Check;

/// <summary>Frecuencia de refresco del monitor principal: la actual, la máxima que admite a esa resolución, y cambiarla.</summary>
public static class DisplayModes
{
    private const int EnumCurrentSettings = -1;
    private const uint DmDisplayFrequency = 0x400000;
    private const uint CdsUpdateRegistry = 0x1;
    private const uint CdsTest = 0x2;
    private const int DispChangeSuccessful = 0;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DevMode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        public ushort SpecVersion;
        public ushort DriverVersion;
        public ushort Size;
        public ushort DriverExtra;
        public uint Fields;
        public int PositionX;
        public int PositionY;
        public uint DisplayOrientation;
        public uint DisplayFixedOutput;
        public short Color;
        public short Duplex;
        public short YResolution;
        public short TtOption;
        public short Collate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string FormName;
        public ushort LogPixels;
        public uint BitsPerPel;
        public uint PelsWidth;
        public uint PelsHeight;
        public uint DisplayFlags;
        public uint DisplayFrequency;
        public uint IcmMethod;
        public uint IcmIntent;
        public uint MediaType;
        public uint DitherType;
        public uint Reserved1;
        public uint Reserved2;
        public uint PanningWidth;
        public uint PanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsW(string? deviceName, int modeNum, ref DevMode mode);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsExW(string? deviceName, ref DevMode mode, IntPtr hwnd, uint flags, IntPtr param);

    // ---------------------------------------------------------- adaptador que dibuja el monitor principal

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayDevice
    {
        public int Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceId;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevicesW(string? device, uint index, ref DisplayDevice displayDevice, uint flags);

    /// <summary>Nombre de la tarjeta gráfica a la que está conectado el monitor principal (la que de verdad dibuja tu escritorio).</summary>
    public static string? PrimaryAdapterName()
    {
        for (uint i = 0; ; i++)
        {
            var device = new DisplayDevice { Size = Marshal.SizeOf<DisplayDevice>(), DeviceName = string.Empty, DeviceString = string.Empty, DeviceId = string.Empty, DeviceKey = string.Empty };
            if (!EnumDisplayDevicesW(null, i, ref device, 0))
                return null;

            const int attached = 0x1, primary = 0x4;
            if ((device.StateFlags & attached) != 0 && (device.StateFlags & primary) != 0)
                return device.DeviceString;
        }
    }

    // ---------------------------------------------------------- frecuencia real que usa Windows (DWM)

    [StructLayout(LayoutKind.Sequential)]
    private struct UnsignedRatio
    {
        public uint Numerator;
        public uint Denominator;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DwmTimingInfo
    {
        public uint Size;
        public UnsignedRatio RateRefresh;
        public ulong QpcRefreshPeriod;
        public UnsignedRatio RateCompose;
        public ulong QpcVBlank;
        public ulong RefreshCount;
        public uint QpcDelta;
        public ulong QpcCompose;
        public ulong FrameCount;
        public ulong RefreshFrameCount;
        public ulong FrameDisplayed;
        public ulong QpcFrameDisplayed;
        public ulong RefreshFrameDisplayed;
        public ulong FrameComplete;
        public ulong QpcFrameComplete;
        public ulong FramePending;
        public ulong QpcFramePending;
        public ulong FramesDisplayed;
        public ulong FramesComplete;
        public ulong FramesPending;
        public ulong FramesAvailable;
        public ulong FramesDropped;
        public ulong FramesMissed;
        public ulong RefreshNextDisplayed;
        public ulong RefreshNextPresented;
        public ulong RefreshesDisplayed;
        public ulong RefreshesPresented;
        public ulong RefreshStarted;
        public ulong PixelsReceived;
        public ulong PixelsDrawn;
        public ulong BuffersEmpty;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetCompositionTimingInfo(IntPtr hwnd, ref DwmTimingInfo info);

    /// <summary>Frecuencia (Hz) a la que Windows está refrescando el escritorio ahora mismo, según el compositor (DWM), con decimales (p. ej. 143,98).</summary>
    public static double? CompositorHz()
    {
        var info = new DwmTimingInfo { Size = (uint)Marshal.SizeOf<DwmTimingInfo>() };
        if (DwmGetCompositionTimingInfo(IntPtr.Zero, ref info) != 0 || info.RateRefresh.Denominator == 0)
            return null;

        return info.RateRefresh.Numerator / (double)info.RateRefresh.Denominator;
    }

    private static DevMode NewMode() => new() { Size = (ushort)Marshal.SizeOf<DevMode>(), DeviceName = string.Empty, FormName = string.Empty };

    public sealed record Info(int Width, int Height, int CurrentHz, int MaxHz);

    /// <summary>Resolución y frecuencia actuales del monitor principal, y la frecuencia más alta que ofrece Windows con esa misma resolución.</summary>
    public static Info? Read()
    {
        var current = NewMode();
        if (!EnumDisplaySettingsW(null, EnumCurrentSettings, ref current))
            return null;

        var max = (int)current.DisplayFrequency;
        for (var i = 0; ; i++)
        {
            var mode = NewMode();
            if (!EnumDisplaySettingsW(null, i, ref mode))
                break;

            if (mode.PelsWidth == current.PelsWidth && mode.PelsHeight == current.PelsHeight && mode.BitsPerPel == current.BitsPerPel)
                max = Math.Max(max, (int)mode.DisplayFrequency);
        }

        return new Info((int)current.PelsWidth, (int)current.PelsHeight, (int)current.DisplayFrequency, max);
    }

    /// <summary>Cambia la frecuencia del monitor principal manteniendo la resolución. Devuelve un mensaje de error o null si salió bien.</summary>
    public static string? SetRefresh(int hz)
    {
        var mode = NewMode();
        if (!EnumDisplaySettingsW(null, EnumCurrentSettings, ref mode))
            return "EnumDisplaySettings failed.";

        mode.DisplayFrequency = (uint)hz;
        mode.Fields = DmDisplayFrequency;

        // Primero se prueba (no cambia nada): si el monitor no admite ese modo se avisa sin tocar la pantalla.
        var test = ChangeDisplaySettingsExW(null, ref mode, IntPtr.Zero, CdsTest, IntPtr.Zero);
        if (test != DispChangeSuccessful)
            return $"ChangeDisplaySettings (test) = {test}";

        var result = ChangeDisplaySettingsExW(null, ref mode, IntPtr.Zero, CdsUpdateRegistry, IntPtr.Zero);
        return result == DispChangeSuccessful ? null : $"ChangeDisplaySettings = {result}";
    }
}
