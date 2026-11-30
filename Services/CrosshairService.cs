using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace WinForge.Services;

/// <summary>Cómo se dibuja una mira: la misma figura se usa en la ventana sobre el juego y en la vista previa de Ajustes.</summary>
public static class CrosshairArt
{
    public static readonly (string Key, string Hex)[] Colors =
    {
        ("Green", "#22FF55"), ("Red", "#FF3B3B"), ("White", "#FFFFFF"), ("Cyan", "#22E5FF"), ("Yellow", "#FFE600"), ("Magenta", "#FF3BDD"),
    };

    public static readonly string[] Styles = { "Cross", "CrossDot", "Dot", "Circle", "CircleDot" };

    public static Color ColorOf(string key) =>
        (Color)ColorConverter.ConvertFromString((Colors.FirstOrDefault(c => c.Key == key).Hex) ?? Colors[0].Hex);

    /// <summary>Tamaño en píxeles de la superficie que necesita la mira (cuadrada).</summary>
    // Windows no deja ventanas más estrechas de ~136 px (SM_CXMINTRACK): la superficie nunca baja de 144 px y la mira se dibuja centrada en ella.
    public static int SurfacePixels(CrosshairSettings s) => Math.Max(144, (s.Size + s.Gap + s.Thickness + 4) * 2);

    /// <summary>Dibuja la mira en un lienzo de <see cref="SurfacePixels"/> píxeles (en píxeles de pantalla, no en unidades de WPF).</summary>
    public static Canvas Build(CrosshairSettings s, double dpiScale)
    {
        var px = SurfacePixels(s);
        var canvas = new Canvas
        {
            Width = px / dpiScale,
            Height = px / dpiScale,
            Opacity = Math.Clamp(s.OpacityPercent, 10, 100) / 100.0,
            SnapsToDevicePixels = true,
            UseLayoutRounding = true,
        };

        var fill = new SolidColorBrush(ColorOf(s.Color));
        fill.Freeze();
        var outline = Brushes.Black;
        var center = px / 2.0;
        var thick = Math.Max(1, s.Thickness);
        var arm = Math.Max(1, s.Size);
        var gap = Math.Max(0, s.Gap);

        void Rect(double x, double y, double w, double h, Brush brush)
        {
            var rectangle = new Rectangle { Width = w / dpiScale, Height = h / dpiScale, Fill = brush };
            Canvas.SetLeft(rectangle, x / dpiScale);
            Canvas.SetTop(rectangle, y / dpiScale);
            canvas.Children.Add(rectangle);
        }

        void Arms(bool withOutline)
        {
            var pad = withOutline ? 1.0 : 0.0;
            var brush = withOutline ? outline : fill;
            // Cuatro brazos con hueco central.
            Rect(center - thick / 2.0 - pad, center - gap - arm - pad, thick + pad * 2, arm + pad * 2, brush);
            Rect(center - thick / 2.0 - pad, center + gap - pad, thick + pad * 2, arm + pad * 2, brush);
            Rect(center - gap - arm - pad, center - thick / 2.0 - pad, arm + pad * 2, thick + pad * 2, brush);
            Rect(center + gap - pad, center - thick / 2.0 - pad, arm + pad * 2, thick + pad * 2, brush);
        }

        void Dot(bool withOutline)
        {
            var size = Math.Max(thick, 2) + (withOutline ? 2 : 0);
            Rect(center - size / 2.0, center - size / 2.0, size, size, withOutline ? outline : fill);
        }

        void Ring(bool withOutline)
        {
            var radius = arm + gap;
            var ellipse = new Ellipse
            {
                Width = radius * 2 / dpiScale,
                Height = radius * 2 / dpiScale,
                Stroke = withOutline ? outline : fill,
                StrokeThickness = (thick + (withOutline ? 2 : 0)) / dpiScale,
            };
            Canvas.SetLeft(ellipse, (center - radius) / dpiScale);
            Canvas.SetTop(ellipse, (center - radius) / dpiScale);
            canvas.Children.Add(ellipse);
        }

        // Primero el contorno negro (se ve sobre fondos claros) y encima el color.
        for (var pass = 0; pass < 2; pass++)
        {
            var o = pass == 0 && s.Outline;
            if (pass == 0 && !s.Outline)
                continue;

            switch (s.Style)
            {
                case "Dot": Dot(o); break;
                case "Circle": Ring(o); break;
                case "CircleDot": Ring(o); Dot(o); break;
                case "CrossDot": Arms(o); Dot(o); break;
                default: Arms(o); break;
            }
        }

        return canvas;
    }
}

/// <summary>Ventana de la mira: transparente, siempre encima, sin foco y atravesable por el ratón.</summary>
public sealed class CrosshairWindow : Window
{
    private const int GwlExStyle = -20;
    private const long WsExTransparent = 0x20;
    private const long WsExToolWindow = 0x80;
    private const long WsExNoActivate = 0x08000000;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);

    public CrosshairWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        UseLayoutRounding = true;
        SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(this).Handle;
            SetWindowLongPtr(handle, GwlExStyle, new IntPtr(GetWindowLongPtr(handle, GwlExStyle).ToInt64() | WsExTransparent | WsExToolWindow | WsExNoActivate));
        };
    }
}

/// <summary>
/// Mira (crosshair) para juegos que no la traen: una ventana pequeña y transparente en el centro del monitor del juego. No toca el juego
/// ni se mete en su memoria. Algunos juegos con anticheat estricto prohíben cualquier cosa dibujada encima: se avisa en la pantalla.
/// </summary>
public sealed class CrosshairService : IDisposable
{
    private const int HotkeyId = 0x5643; // «VC»
    private const int WmHotkey = 0x0312;

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, int flags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hwnd, int id);

    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private CrosshairWindow? _window;
    private HwndSource? _hotkeySource;
    private bool _hotkeyRegistered;
    private int _surfacePx;

    public CrosshairService()
    {
        _timer.Tick += (_, _) => Refresh();
    }

    public event Action? EnabledChanged;

    private static CrosshairSettings Settings => SettingsService.Current.Crosshair;

    /// <summary>Aplica la configuración (se llama al arrancar y cada vez que cambia algo).</summary>
    public void Apply()
    {
        if (!Settings.Enabled)
        {
            _timer.Stop();
            _window?.Close();
            _window = null;
            UnregisterHotkey();
            return;
        }

        RegisterHotkey();
        _timer.Start();
        Redraw();
        Refresh();
    }

    /// <summary>Vuelve a dibujar la mira (tras cambiar estilo, color o tamaño).</summary>
    public void Redraw()
    {
        if (!Settings.Enabled)
            return;

        _window ??= new CrosshairWindow();
        var dpi = VisualTreeHelper.GetDpi(_window).DpiScaleX;
        _surfacePx = CrosshairArt.SurfacePixels(Settings);
        _window.Content = CrosshairArt.Build(Settings, dpi);
        if (!_window.IsVisible)
            _window.Show();

        Refresh();
    }

    private void Refresh()
    {
        if (_window is null || !Settings.Enabled)
            return;

        var handle = new WindowInteropHelper(_window).Handle;
        if (handle == IntPtr.Zero)
            return;

        var show = !Settings.Hidden && (Settings.When == "Always" || OverlayService.IsGameInFrontNow());
        if (!show)
        {
            _window.Visibility = Visibility.Hidden;
            return;
        }

        var reference = GetForegroundWindow();
        var monitor = MonitorFromWindow(reference == IntPtr.Zero ? handle : reference, 1);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info))
            return;

        if (_window.Visibility != Visibility.Visible)
            _window.Visibility = Visibility.Visible;

        var area = info.Monitor;
        var x = (area.Left + area.Right) / 2 - _surfacePx / 2 + Settings.OffsetX;
        var y = (area.Top + area.Bottom) / 2 - _surfacePx / 2 + Settings.OffsetY;
        // 0x0001 SIZE | 0x0010 NOACTIVATE | 0x0040 SHOWWINDOW; HWND_TOPMOST = -1
        SetWindowPos(handle, new IntPtr(-1), x, y, 0, 0, 0x0001 | 0x0010 | 0x0040);
    }

    // ------------------------------------------------------------------ tecla de acceso rápido

    private void RegisterHotkey()
    {
        UnregisterHotkey();
        if (!OverlayService.TryParseHotkey(Settings.Hotkey, out var modifiers, out var key))
            return;

        _hotkeySource ??= CreateMessageWindow();
        _hotkeyRegistered = RegisterHotKey(_hotkeySource.Handle, HotkeyId, modifiers | 0x4000, key);
    }

    private void UnregisterHotkey()
    {
        if (_hotkeyRegistered && _hotkeySource is not null)
            UnregisterHotKey(_hotkeySource.Handle, HotkeyId);

        _hotkeyRegistered = false;
    }

    /// <summary>Cambia la tecla sin tener que desactivar la mira (si la mira está apagada, la tecla no se registra).</summary>
    public void HotkeyChanged()
    {
        if (Settings.Enabled)
            RegisterHotkey();
    }

    private HwndSource CreateMessageWindow()
    {
        var source = new HwndSource(new HwndSourceParameters("VGCCrosshairHotkey") { ParentWindow = new IntPtr(-3), Width = 0, Height = 0 });
        source.AddHook((IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled) =>
        {
            if (message == WmHotkey && wParam.ToInt32() == HotkeyId)
            {
                handled = true;
                Application.Current?.Dispatcher.InvokeAsync(() =>
                {
                    // La tecla solo oculta o muestra la mira; no la «apaga» del todo.
                    Settings.Hidden = !Settings.Hidden;
                    SettingsService.Save();
                    Refresh();
                    EnabledChanged?.Invoke();
                });
            }

            return IntPtr.Zero;
        });
        return source;
    }

    public void Dispose()
    {
        _timer.Stop();
        UnregisterHotkey();
        _hotkeySource?.Dispose();
        _hotkeySource = null;
        _window?.Close();
        _window = null;
    }
}
