using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using WinForge.Core.Common;
using WinForge.Core.Memory;
using WinForge.Core.Monitor;
using WinForge.Core.Overlay;
using WinForge.Core.Platform;
using WinForge.Localization;
using WinForge.ViewModels;
using WinForge.Views;

namespace WinForge.Services;

/// <summary>Una lectura completa de todo lo que puede mostrar el overlay. Los null no están disponibles en este equipo.</summary>
public sealed record OverlayReading(
    FrameStats? Frames, double? CpuLoad, double? CpuTemp, double? CpuClockMhz, double? CpuPowerW,
    double? GpuLoad, double? GpuTemp, double? GpuClockMhz, double? GpuMemClockMhz, double? GpuPowerW,
    double? VramUsedMb, double? VramTotalMb, double RamUsedGb, double RamTotalGb, double? PingMs);

/// <summary>
/// Overlay de rendimiento: una ventana transparente y «a través de la que se hace clic» que se dibuja encima del juego (en ventana o sin bordes) con
/// FPS, tirones, temperaturas, frecuencias, consumo, VRAM y RAM. Es una ventana más de Windows: no se inyecta en ningún juego. Los datos son reales
/// (LibreHardwareMonitor para temperaturas y frecuencias, PresentMon para los FPS).
/// </summary>
public sealed class OverlayService : IDisposable
{
    private const int HotkeyId = 0x5643;
    private const int WmHotkey = 0x0312;

    private readonly object _io = new();
    private readonly FrameMonitor _frames = new();
    private readonly SystemSensors _system = new();
    private readonly HardwareSensors _hardware = new();
    private readonly LatencyProbe _latency = new();
    private readonly Dictionary<int, string> _names = new();

    private System.Threading.Timer? _timer;
    private int _ticking;
    private int _tick;
    private bool _preview;
    private bool _hardwareTried;
    private SensorValue[] _values = Array.Empty<SensorValue>();
    private double? _ping;
    private OverlayWindow? _window;
    private HwndSource? _hotkeySource;
    private bool _hotkeyRegistered;
    private OverlayReading? _last;

    public OverlayModel Model { get; } = new();

    /// <summary>Estado del contador de FPS: Ready, NotInstalled, AccessDenied, Waiting, Failed.</summary>
    public string FpsState { get; private set; } = "NotInstalled";

    public string FpsDetail { get; private set; } = string.Empty;

    public OverlayReading? Last => _last;

    /// <summary>La tecla de acceso rápido cambió el estado «Activado» (para que la pantalla lo refleje).</summary>
    public event Action? EnabledChanged;

    /// <summary>Se refrescó el estado del contador de FPS o de los sensores.</summary>
    public event Action? StatusChanged;

    private static OverlaySettings Settings => SettingsService.Current.Overlay;

    // ------------------------------------------------------------------ puesta en marcha

    /// <summary>Aplica la configuración: reconstruye las líneas, registra la tecla, arranca o detiene la lectura y muestra u oculta la ventana.</summary>
    public void Apply()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
            return;

        if (!dispatcher.CheckAccess())
        {
            dispatcher.InvokeAsync(Apply);
            return;
        }

        var settings = Settings;
        Model.Scale = Math.Clamp(settings.ScalePercent, 60, 200) / 100.0;
        Model.PanelOpacity = Math.Clamp(settings.OpacityPercent, 30, 100) / 100.0;
        Model.IsHorizontal = settings.Layout == "Horizontal";
        RebuildLines();
        RegisterHotkey();

        var active = settings.Enabled || _preview;
        if (active)
        {
            _timer ??= new System.Threading.Timer(_ => Tick(), null, TimeSpan.Zero, TimeSpan.FromMilliseconds(500));
            UpdateFrameMonitor();
        }
        else
        {
            _timer?.Dispose();
            _timer = null;
            _frames.Stop();
            CloseHardware();
            FpsState = FrameMonitor.IsInstalled ? "Ready" : "NotInstalled";
        }

        if (!settings.Enabled)
            _window?.Hide();

        StatusChanged?.Invoke();
    }

    /// <summary>La pantalla del overlay está a la vista: se lee en directo para mostrar la vista previa aunque el overlay esté apagado.</summary>
    public void SetPreview(bool preview)
    {
        _preview = preview;
        Apply();
    }

    /// <summary>Entra o sale del modo mover (el overlay se puede arrastrar).</summary>
    public void SetMoveMode(bool move)
    {
        Model.IsMoveMode = move;
        _window?.ApplyInteractivity();
        if (move)
        {
            EnsureWindow();
            _window!.Show();
            _window.ApplyInteractivity();
            PositionWindow();
        }
        else
        {
            SaveDraggedPosition();
        }
    }

    private void UpdateFrameMonitor()
    {
        var settings = Settings;
        var wantsFps = settings.Fps || settings.FrameTime || settings.OnePercentLow;
        if (!wantsFps)
        {
            _frames.Stop();
            FpsState = "Ready";
            return;
        }

        if (!FrameMonitor.IsInstalled)
        {
            FpsState = "NotInstalled";
            return;
        }

        if (_frames.IsRunning || _frames.Start())
        {
            FpsState = "Waiting";
        }
        else
        {
            FpsState = _frames.LastError == "access-denied" ? "AccessDenied" : "Failed";
            FpsDetail = _frames.LastError;
        }
    }

    /// <summary>Se llama tras instalar o quitar PresentMon.</summary>
    public void RefreshFrameComponent()
    {
        _frames.Stop();
        UpdateFrameMonitor();
        StatusChanged?.Invoke();
    }

    // ------------------------------------------------------------------ líneas

    private void RebuildLines()
    {
        var s = Settings;
        var lines = new List<OverlayLine>();

        var fps = new List<OverlaySegment>();
        if (s.Fps) fps.Add(new OverlaySegment("fps"));
        if (s.OnePercentLow) fps.Add(new OverlaySegment("low"));
        if (s.FrameTime) fps.Add(new OverlaySegment("ms"));
        if (fps.Count > 0) lines.Add(new OverlayLine("fps", "FPS", fps));

        var cpu = new List<OverlaySegment>();
        if (s.CpuLoad) cpu.Add(new OverlaySegment("load"));
        if (s.CpuTemp) cpu.Add(new OverlaySegment("temp"));
        if (s.CpuClock) cpu.Add(new OverlaySegment("clock"));
        if (s.CpuPower) cpu.Add(new OverlaySegment("power"));
        if (cpu.Count > 0) lines.Add(new OverlayLine("cpu", "CPU", cpu));

        var gpu = new List<OverlaySegment>();
        if (s.GpuLoad) gpu.Add(new OverlaySegment("load"));
        if (s.GpuTemp) gpu.Add(new OverlaySegment("temp"));
        if (s.GpuClock) gpu.Add(new OverlaySegment("clock"));
        if (s.GpuMemClock) gpu.Add(new OverlaySegment("memclock"));
        if (s.GpuPower) gpu.Add(new OverlaySegment("power"));
        if (gpu.Count > 0) lines.Add(new OverlayLine("gpu", "GPU", gpu));

        if (s.Vram) lines.Add(new OverlayLine("vram", "VRAM", new[] { new OverlaySegment("vram") }));
        if (s.Ram) lines.Add(new OverlayLine("ram", "RAM", new[] { new OverlaySegment("ram") }));
        if (s.Ping) lines.Add(new OverlayLine("ping", "PING", new[] { new OverlaySegment("ping") }));

        Model.Lines.Clear();
        foreach (var line in lines)
            Model.Lines.Add(line);

        if (_last is not null)
            ShowReading(_last);
    }

    // ------------------------------------------------------------------ lectura (hilo de fondo)

    private void Tick()
    {
        if (Interlocked.Exchange(ref _ticking, 1) == 1)
            return;

        try
        {
            var settings = Settings;
            var foreground = ForegroundName();
            var tick = Interlocked.Increment(ref _tick);

            MonitorSample system;
            lock (_io)
            {
                system = _system.Sample();
                if (tick % 2 == 0 || _values.Length == 0)
                    ReadHardware(settings);
            }

            if (settings.Ping && tick % 4 == 0)
                _ = PingAsync();

            var stats = _frames.IsRunning ? _frames.Read(foreground) : null;
            var reading = Build(system, stats);
            _last = reading;

            Application.Current?.Dispatcher.InvokeAsync(() => OnTick(reading, foreground));
        }
        catch (Exception ex)
        {
            ChangeLog.Warning($"Overlay: {ex.Message}");
        }
        finally
        {
            Volatile.Write(ref _ticking, 0);
        }
    }

    private async Task PingAsync()
    {
        var host = SettingsService.Current.Network.PingTargets
            .Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "1.1.1.1";
        var sample = await _latency.ProbeAsync(host);
        _ping = sample.LastMs;
    }

    /// <summary>Los sensores de temperatura, frecuencia y consumo se abren la primera vez que hacen falta (tarda un par de segundos).</summary>
    private void ReadHardware(OverlaySettings s)
    {
        var needs = s.CpuTemp || s.CpuClock || s.CpuPower || s.GpuTemp || s.GpuClock || s.GpuMemClock || s.GpuPower || s.Vram;
        if (!needs)
            return;

        if (!_hardware.IsOpen)
        {
            if (_hardwareTried)
                return;

            _hardwareTried = true;
            try
            {
                _hardware.Open();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                ChangeLog.Warning($"Overlay: {ex.Message}");
                return;
            }
        }

        _values = _hardware.Update();
    }

    private void CloseHardware()
    {
        lock (_io)
        {
            _hardware.Close();
            _hardwareTried = false;
            _values = Array.Empty<SensorValue>();
        }
    }

    private OverlayReading Build(MonitorSample system, FrameStats? frames)
    {
        double? cpuTemp = null, cpuClock = null, cpuPower = null, gpuLoad = null, gpuTemp = null, gpuClock = null, gpuMem = null, gpuPower = null, vramUsed = null, vramTotal = null;

        lock (_io)
        {
            var cpu = _hardware.Hardware.FirstOrDefault(h => h.Kind == HardwareKind.Cpu);
            if (cpu is not null)
            {
                cpuTemp = Pick(cpu, SensorKind.Temperature, "Core (Tctl/Tdie)", "CPU Package", "Core Max", "Core (Tdie)", "Package");
                cpuClock = Average(cpu, SensorKind.Clock, "Core #");
                cpuPower = Pick(cpu, SensorKind.Power, "Package", "CPU Package");
            }

            // Si hay varias gráficas, se usa la que más sensores da (la dedicada).
            var gpu = _hardware.Hardware.Where(h => h.Kind == HardwareKind.Gpu).OrderByDescending(h => h.Sensors.Count).FirstOrDefault();
            if (gpu is not null)
            {
                gpuLoad = Pick(gpu, SensorKind.Load, "GPU Core");
                gpuTemp = Pick(gpu, SensorKind.Temperature, "GPU Core", "GPU Hot Spot", "GPU Temperature");
                gpuClock = Pick(gpu, SensorKind.Clock, "GPU Core");
                gpuMem = Pick(gpu, SensorKind.Clock, "GPU Memory");
                gpuPower = Pick(gpu, SensorKind.Power, "GPU Package", "GPU Total Board Power", "GPU Power", "GPU Core");
                vramUsed = Pick(gpu, SensorKind.DataMb, "GPU Memory Used", "D3D Dedicated Memory Used", "GPU Dedicated Memory Used");
                vramTotal = Pick(gpu, SensorKind.DataMb, "GPU Memory Total", "D3D Dedicated Memory Total");
            }
        }

        gpuLoad ??= system.Gpu?.UsagePercent;
        gpuTemp ??= system.Gpu?.TemperatureC;
        gpuPower ??= system.Gpu?.PowerWatts;
        vramUsed ??= system.Gpu?.VramUsedMb;
        vramTotal ??= system.Gpu?.VramTotalMb;

        return new OverlayReading(frames, system.CpuPercent, cpuTemp, cpuClock, cpuPower, gpuLoad, gpuTemp, gpuClock, gpuMem, gpuPower,
            vramUsed, vramTotal, system.RamUsedBytes / 1073741824.0, system.RamTotalBytes / 1073741824.0, _ping);
    }

    private double? Pick(HardwareInfo hardware, SensorKind kind, params string[] names)
    {
        foreach (var name in names)
        {
            for (var i = 0; i < hardware.Sensors.Count; i++)
            {
                var sensor = hardware.Sensors[i];
                if (sensor.Kind == kind && sensor.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    var value = Value(hardware, i);
                    if (value is > 0)
                        return value;
                }
            }
        }

        return null;
    }

    private double? Average(HardwareInfo hardware, SensorKind kind, string prefix)
    {
        var values = new List<double>();
        for (var i = 0; i < hardware.Sensors.Count; i++)
        {
            var sensor = hardware.Sensors[i];
            if (sensor.Kind == kind && sensor.Name.Contains(prefix, StringComparison.OrdinalIgnoreCase) && Value(hardware, i) is { } value and > 0)
                values.Add(value);
        }

        return values.Count == 0 ? null : values.Average();
    }

    private double? Value(HardwareInfo hardware, int index)
    {
        var position = hardware.FirstIndex + index;
        return position < _values.Length ? _values[position].Value : null;
    }

    // ------------------------------------------------------------------ pantalla (hilo de la interfaz)

    private void OnTick(OverlayReading reading, string foreground)
    {
        ShowReading(reading);
        Model.Application = reading.Frames?.Application ?? string.Empty;

        // Estado del contador de FPS.
        if (_frames.IsRunning)
            FpsState = reading.Frames is null ? "Waiting" : "Ready";
        else if (FrameMonitor.IsInstalled && (Settings.Fps || Settings.FrameTime || Settings.OnePercentLow))
            FpsState = _frames.LastError == "access-denied" ? "AccessDenied" : "Failed";

        if (!Settings.Enabled)
            return;

        var show = Settings.When == "Always" || Model.IsMoveMode || IsGameForeground(foreground);
        if (!show)
        {
            _window?.Hide();
            return;
        }

        EnsureWindow();
        if (!_window!.IsVisible)
            _window.Show();

        PositionWindow();
    }

    private void ShowReading(OverlayReading r)
    {
        foreach (var line in Model.Lines)
        {
            foreach (var segment in line.Segments)
                Fill(line.Key, segment, r);
        }
    }

    private static void Fill(string line, OverlaySegment segment, OverlayReading r)
    {
        static string N0(double v) => v.ToString("0", CultureInfo.CurrentCulture);
        static string Ghz(double mhz) => (mhz / 1000.0).ToString("0.00", CultureInfo.CurrentCulture) + " GHz";

        (string Text, System.Windows.Media.Brush Brush) result = (line, segment.Key) switch
        {
            ("fps", "fps") => r.Frames is { } f ? (N0(f.Fps), OverlayBrushes.ForFps(f.Fps)) : ("—", OverlayBrushes.Muted),
            ("fps", "low") => r.Frames?.Low1Fps is { } low ? ("1% " + N0(low), OverlayBrushes.ForFps(low)) : ("1% —", OverlayBrushes.Muted),
            ("fps", "ms") => r.Frames is { } f2 ? (f2.FrameMs.ToString("0.0", CultureInfo.CurrentCulture) + " ms", OverlayBrushes.Normal) : ("— ms", OverlayBrushes.Muted),

            ("cpu", "load") => r.CpuLoad is { } cl ? (N0(cl) + "%", OverlayBrushes.ForLoad(cl)) : ("—", OverlayBrushes.Muted),
            ("cpu", "temp") => r.CpuTemp is { } ct ? (N0(ct) + "°C", OverlayBrushes.ForTemperature(ct)) : ("—°C", OverlayBrushes.Muted),
            ("cpu", "clock") => r.CpuClockMhz is { } cc ? (Ghz(cc), OverlayBrushes.Normal) : ("— GHz", OverlayBrushes.Muted),
            ("cpu", "power") => r.CpuPowerW is { } cp ? (N0(cp) + " W", OverlayBrushes.Normal) : ("— W", OverlayBrushes.Muted),

            ("gpu", "load") => r.GpuLoad is { } gl ? (N0(gl) + "%", OverlayBrushes.ForLoad(gl)) : ("—", OverlayBrushes.Muted),
            ("gpu", "temp") => r.GpuTemp is { } gt ? (N0(gt) + "°C", OverlayBrushes.ForTemperature(gt)) : ("—°C", OverlayBrushes.Muted),
            ("gpu", "clock") => r.GpuClockMhz is { } gc ? (Ghz(gc), OverlayBrushes.Normal) : ("— GHz", OverlayBrushes.Muted),
            ("gpu", "memclock") => r.GpuMemClockMhz is { } gm ? ("VRAM " + Ghz(gm), OverlayBrushes.Normal) : ("VRAM —", OverlayBrushes.Muted),
            ("gpu", "power") => r.GpuPowerW is { } gp ? (N0(gp) + " W", OverlayBrushes.Normal) : ("— W", OverlayBrushes.Muted),

            ("vram", _) => r.VramUsedMb is { } vu
                ? ((vu / 1024).ToString("0.0", CultureInfo.CurrentCulture) + (r.VramTotalMb is { } vt ? " / " + (vt / 1024).ToString("0.0", CultureInfo.CurrentCulture) : string.Empty) + " GB", OverlayBrushes.Normal)
                : ("—", OverlayBrushes.Muted),
            ("ram", _) => (r.RamUsedGb.ToString("0.0", CultureInfo.CurrentCulture) + " / " + r.RamTotalGb.ToString("0.0", CultureInfo.CurrentCulture) + " GB", OverlayBrushes.Normal),
            ("ping", _) => r.PingMs is { } pm ? (N0(pm) + " ms", pm < 50 ? OverlayBrushes.Good : pm < 100 ? OverlayBrushes.Warn : OverlayBrushes.Bad) : ("— ms", OverlayBrushes.Muted),
            _ => ("—", OverlayBrushes.Muted),
        };

        segment.Text = result.Text;
        segment.Brush = result.Brush;
    }

    // ------------------------------------------------------------------ juego delante

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, int flags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, System.Text.StringBuilder name, int max);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hwnd, int id);

    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public Rect Monitor;
        public Rect Work;
        public uint Flags;
    }

    private static readonly string[] NotGames =
    {
        "explorer", "searchhost", "shellexperiencehost", "startmenuexperiencehost", "lockapp", "textinputhost", "applicationframehost", "systemsettings", "vgcoptimizer",
    };

    private string ForegroundName()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero)
            return string.Empty;

        GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == 0)
            return string.Empty;

        lock (_names)
        {
            if (_names.TryGetValue((int)pid, out var cached))
                return cached;

            try
            {
                using var process = Process.GetProcessById((int)pid);
                var name = process.ProcessName + ".exe";
                if (_names.Count > 64)
                    _names.Clear();

                _names[(int)pid] = name;
                return name;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return string.Empty;
            }
        }
    }

    /// <summary>¿Hay un juego delante ahora mismo? (lo usan otras ventanas sobre el juego, como la mira.)</summary>
    public static bool IsGameInFrontNow()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero)
            return false;

        GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == 0)
            return false;

        try
        {
            using var process = Process.GetProcessById((int)pid);
            return IsGameForeground(process.ProcessName + ".exe");
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Hay un juego delante si es uno de la lista del Modo Juego o si ocupa toda la pantalla (pantalla completa o sin bordes).</summary>
    private static bool IsGameForeground(string foreground)
    {
        if (foreground.Length == 0)
            return false;

        var bare = ProcessControl.NormalizeName(foreground);
        if (SettingsService.Current.GameMode.Games.Any(g => ProcessControl.NormalizeName(g).Equals(bare, StringComparison.OrdinalIgnoreCase)))
            return true;

        if (NotGames.Contains(bare, StringComparer.OrdinalIgnoreCase))
            return false;

        var hwnd = GetForegroundWindow();
        var monitor = MonitorFromWindow(hwnd, 2);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info) || !GetWindowRect(hwnd, out var rect))
            return false;

        var className = new System.Text.StringBuilder(64);
        GetClassName(hwnd, className, className.Capacity);
        if (className.ToString() is "Progman" or "WorkerW" or "Shell_TrayWnd")
            return false;

        return rect.Left <= info.Monitor.Left && rect.Top <= info.Monitor.Top && rect.Right >= info.Monitor.Right && rect.Bottom >= info.Monitor.Bottom;
    }

    // ------------------------------------------------------------------ ventana

    private void EnsureWindow()
    {
        if (_window is not null)
            return;

        _window = new OverlayWindow(Model);
        _window.Dragged += SaveDraggedPosition;
        _window.MoveFinished += () =>
        {
            Model.IsMoveMode = false;
            SaveDraggedPosition();
            StatusChanged?.Invoke();
        };

        _window.Show();
        _window.ApplyInteractivity();
    }

    /// <summary>Coloca la ventana en la esquina elegida del monitor donde está el juego (o en el principal).</summary>
    private void PositionWindow()
    {
        if (_window is null || Model.IsMoveMode && _window.IsDragging)
            return;

        var handle = new WindowInteropHelper(_window).Handle;
        if (handle == IntPtr.Zero)
            return;

        var reference = GetForegroundWindow();
        var monitor = MonitorFromWindow(reference == IntPtr.Zero ? handle : reference, 1);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info))
            return;

        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(_window);
        var width = (int)Math.Ceiling(_window.ActualWidth * dpi.DpiScaleX);
        var height = (int)Math.Ceiling(_window.ActualHeight * dpi.DpiScaleY);
        var margin = (int)(16 * dpi.DpiScaleX);
        var area = info.Monitor;
        var settings = Settings;

        int x, y;
        switch (settings.Corner)
        {
            case "TopRight": x = area.Right - width - margin; y = area.Top + margin; break;
            case "BottomLeft": x = area.Left + margin; y = area.Bottom - height - margin; break;
            case "BottomRight": x = area.Right - width - margin; y = area.Bottom - height - margin; break;
            case "Custom":
                x = area.Left + (int)(settings.CustomX * (area.Right - area.Left));
                y = area.Top + (int)(settings.CustomY * (area.Bottom - area.Top));
                break;
            default: x = area.Left + margin; y = area.Top + margin; break;
        }

        // 0x0001 SIZE | 0x0010 NOACTIVATE | 0x0040 SHOWWINDOW; HWND_TOPMOST = -1
        SetWindowPos(handle, new IntPtr(-1), x, y, 0, 0, 0x0001 | 0x0010 | 0x0040);
    }

    /// <summary>Guarda donde quedó el overlay tras arrastrarlo (como fracción del monitor, para que valga con otra resolución).</summary>
    private void SaveDraggedPosition()
    {
        if (_window is null)
            return;

        var handle = new WindowInteropHelper(_window).Handle;
        var monitor = MonitorFromWindow(handle, 1);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (handle == IntPtr.Zero || monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info) || !GetWindowRect(handle, out var rect))
            return;

        var width = Math.Max(1, info.Monitor.Right - info.Monitor.Left);
        var height = Math.Max(1, info.Monitor.Bottom - info.Monitor.Top);
        var settings = Settings;
        settings.Corner = "Custom";
        settings.CustomX = Math.Clamp((rect.Left - info.Monitor.Left) / (double)width, 0, 0.95);
        settings.CustomY = Math.Clamp((rect.Top - info.Monitor.Top) / (double)height, 0, 0.95);
        SettingsService.Save();
        StatusChanged?.Invoke();
    }

    // ------------------------------------------------------------------ tecla de acceso rápido

    private void RegisterHotkey()
    {
        UnregisterHotkey();
        if (!TryParseHotkey(Settings.Hotkey, out var modifiers, out var key))
            return;

        _hotkeySource ??= CreateMessageWindow();
        _hotkeyRegistered = RegisterHotKey(_hotkeySource.Handle, HotkeyId, modifiers | 0x4000, key); // MOD_NOREPEAT
    }

    private void UnregisterHotkey()
    {
        if (_hotkeyRegistered && _hotkeySource is not null)
            UnregisterHotKey(_hotkeySource.Handle, HotkeyId);

        _hotkeyRegistered = false;
    }

    private HwndSource CreateMessageWindow()
    {
        // Ventana "solo mensajes": existe aunque la app esté oculta en la bandeja y no se ve nunca.
        var source = new HwndSource(new HwndSourceParameters("VGCOverlayHotkey") { ParentWindow = new IntPtr(-3), Width = 0, Height = 0 });
        source.AddHook((IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled) =>
        {
            if (message == WmHotkey && wParam.ToInt32() == HotkeyId)
            {
                handled = true;
                Application.Current?.Dispatcher.InvokeAsync(ToggleFromHotkey);
            }

            return IntPtr.Zero;
        });
        return source;
    }

    private void ToggleFromHotkey()
    {
        Settings.Enabled = !Settings.Enabled;
        SettingsService.Save();
        Apply();
        EnabledChanged?.Invoke();
    }

    /// <summary>«Ctrl+Shift+F10», «F9»… → modificadores y código de tecla de Windows.</summary>
    public static bool TryParseHotkey(string text, out uint modifiers, out uint key)
    {
        modifiers = 0;
        key = 0;
        if (string.IsNullOrWhiteSpace(text) || text.Equals("None", StringComparison.OrdinalIgnoreCase))
            return false;

        foreach (var part in text.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            switch (part.ToUpperInvariant())
            {
                case "CTRL": modifiers |= 0x0002; break;
                case "ALT": modifiers |= 0x0001; break;
                case "SHIFT": modifiers |= 0x0004; break;
                default:
                    if (part.Length >= 2 && part[0] is 'F' or 'f' && int.TryParse(part[1..], out var number) && number is >= 1 and <= 24)
                        key = (uint)(0x70 + number - 1);
                    else if (part.Length == 1 && char.IsLetterOrDigit(part[0]))
                        key = char.ToUpperInvariant(part[0]);
                    break;
            }
        }

        return key != 0;
    }

    // ------------------------------------------------------------------ cierre

    public void Dispose()
    {
        _timer?.Dispose();
        _timer = null;
        UnregisterHotkey();
        _hotkeySource?.Dispose();
        _hotkeySource = null;
        _frames.Dispose();
        _window?.Close();
        _window = null;
        lock (_io)
        {
            _hardware.Dispose();
            _system.Dispose();
        }

        _latency.Dispose();
    }
}
