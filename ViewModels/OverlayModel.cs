using System.Collections.ObjectModel;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;

namespace WinForge.ViewModels;

/// <summary>Un dato dentro de una línea del overlay (p. ej. «62 °C»), con el color que le toca.</summary>
public sealed class OverlaySegment : ObservableObject
{
    private string _text = "—";
    private Brush _brush = OverlayBrushes.Normal;

    public OverlaySegment(string key) => Key = key;

    public string Key { get; }
    public string Text { get => _text; set => SetProperty(ref _text, value); }
    public Brush Brush { get => _brush; set => SetProperty(ref _brush, value); }
}

/// <summary>Una línea del overlay: su nombre («CPU») y sus datos.</summary>
public sealed class OverlayLine : ObservableObject
{
    public OverlayLine(string key, string label, IEnumerable<OverlaySegment> segments)
    {
        Key = key;
        Label = label;
        Segments = new ObservableCollection<OverlaySegment>(segments);
    }

    public string Key { get; }
    public string Label { get; }
    public ObservableCollection<OverlaySegment> Segments { get; }
}

public static class OverlayBrushes
{
    public static readonly Brush Normal = Make(0xE6, 0xE6, 0xEA);
    public static readonly Brush Muted = Make(0x9A, 0x9A, 0xA8);
    public static readonly Brush Good = Make(0x34, 0xD3, 0x99);
    public static readonly Brush Warn = Make(0xF5, 0xA5, 0x24);
    public static readonly Brush Bad = Make(0xF8, 0x71, 0x71);
    public static readonly Brush Accent = Make(0xA7, 0x8B, 0xFA);

    private static Brush Make(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    public static Brush ForTemperature(double celsius) => celsius < 70 ? Good : celsius < 85 ? Warn : Bad;
    public static Brush ForLoad(double percent) => percent < 85 ? Normal : percent < 97 ? Warn : Bad;
    public static Brush ForFps(double fps) => fps >= 60 ? Good : fps >= 30 ? Warn : Bad;
}

/// <summary>
/// Lo que se ve en el overlay (y en su vista previa): las líneas que el usuario eligió, con los datos de ahora mismo, y cómo se dibujan
/// (escala, transparencia, vertical u horizontal). El servicio lo actualiza; la ventana y la vista previa solo lo muestran.
/// </summary>
public sealed class OverlayModel : ObservableObject
{
    private string _application = string.Empty;
    private double _scale = 1;
    private double _opacity = 0.85;
    private bool _isHorizontal;
    private bool _isMoveMode;

    public ObservableCollection<OverlayLine> Lines { get; } = new();

    /// <summary>Nombre del programa al que pertenecen los FPS (el que tienes delante).</summary>
    public string Application { get => _application; set { if (SetProperty(ref _application, value)) OnPropertyChanged(nameof(HasApplication)); } }

    public bool HasApplication => _application.Length > 0;
    public double Scale { get => _scale; set => SetProperty(ref _scale, value); }
    public double PanelOpacity { get => _opacity; set => SetProperty(ref _opacity, value); }
    public bool IsHorizontal { get => _isHorizontal; set => SetProperty(ref _isHorizontal, value); }

    /// <summary>Modo mover: el overlay se puede agarrar con el ratón para colocarlo donde quieras.</summary>
    public bool IsMoveMode { get => _isMoveMode; set => SetProperty(ref _isMoveMode, value); }
}
