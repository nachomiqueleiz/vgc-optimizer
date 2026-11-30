using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using WinForge.Localization;

namespace WinForge.Views;

/// <summary>
/// Prueba de píxeles muertos y de uniformidad: la pantalla entera en un color liso. Clic, espacio o flecha derecha cambian de color; flecha
/// izquierda vuelve atrás; Esc cierra. En un color liso un píxel que no cambia (siempre negro, siempre blanco o de otro color) se ve a simple vista.
/// </summary>
public sealed class ScreenTestWindow : Window
{
    private static readonly (string Name, Color Color)[] Colors =
    {
        ("Negro", Color.FromRgb(0, 0, 0)), ("Blanco", Color.FromRgb(255, 255, 255)), ("Rojo", Color.FromRgb(255, 0, 0)), ("Verde", Color.FromRgb(0, 255, 0)),
        ("Azul", Color.FromRgb(0, 0, 255)), ("Gris", Color.FromRgb(128, 128, 128)),
    };

    private readonly TextBlock _hint = new() { FontSize = 18, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 40) };
    private readonly Grid _root = new();
    private int _index;

    public ScreenTestWindow()
    {
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        WindowState = WindowState.Maximized;
        Topmost = true;
        ShowInTaskbar = false;
        Content = _root;
        _root.Children.Add(_hint);
        Cursor = Cursors.None;
        Apply();

        MouseLeftButtonDown += (_, _) => Next(1);
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
                Close();
            else if (e.Key is Key.Space or Key.Right or Key.Enter)
                Next(1);
            else if (e.Key is Key.Left or Key.Back)
                Next(-1);
        };

        // El texto de ayuda desaparece solo para no tapar la prueba.
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            _hint.Visibility = Visibility.Collapsed;
        };
        timer.Start();
        Loaded += (_, _) => Focus();
    }

    private void Next(int step)
    {
        _index = (_index + step + Colors.Length) % Colors.Length;
        Apply();
    }

    private void Apply()
    {
        var (_, color) = Colors[_index];
        _root.Background = new SolidColorBrush(color);
        var dark = color.R + color.G + color.B < 300;
        _hint.Foreground = dark ? Brushes.White : Brushes.Black;
        _hint.Text = LocalizationManager.T("Tests.Monitor.ScreenHint", _index + 1, Colors.Length);
    }
}
