using System.Windows;
using System.Windows.Controls;

namespace WinForge.Views;

/// <summary>Barra de título propia de la app (la de Windows se quita): minimizar, maximizar/restaurar y cerrar, con el estilo del tema.</summary>
public partial class TitleBar : UserControl
{
    public static readonly DependencyProperty TitleProperty =
        DependencyProperty.Register(nameof(Title), typeof(string), typeof(TitleBar), new PropertyMetadata(string.Empty, (d, e) => ((TitleBar)d).TitleText.Text = (string)e.NewValue));

    public static readonly DependencyProperty ShowMinimizeProperty =
        DependencyProperty.Register(nameof(ShowMinimize), typeof(bool), typeof(TitleBar), new PropertyMetadata(true, (d, e) => ((TitleBar)d).UpdateButtons()));

    public static readonly DependencyProperty ShowMaximizeProperty =
        DependencyProperty.Register(nameof(ShowMaximize), typeof(bool), typeof(TitleBar), new PropertyMetadata(true, (d, e) => ((TitleBar)d).UpdateButtons()));

    private Window? _window;

    public TitleBar()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            _window = Window.GetWindow(this);
            if (_window is not null)
                _window.StateChanged += (_, _) => UpdateButtons();

            UpdateButtons();
        };
    }

    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public bool ShowMinimize { get => (bool)GetValue(ShowMinimizeProperty); set => SetValue(ShowMinimizeProperty, value); }
    public bool ShowMaximize { get => (bool)GetValue(ShowMaximizeProperty); set => SetValue(ShowMaximizeProperty, value); }

    private void UpdateButtons()
    {
        if (MinButton is null)
            return;

        MinButton.Visibility = ShowMinimize ? Visibility.Visible : Visibility.Collapsed;
        MaxButton.Visibility = ShowMaximize ? Visibility.Visible : Visibility.Collapsed;

        // Maximizada, el botón pasa a "restaurar" (dos cuadrados); si no, a "maximizar" (un cuadrado).
        MaxButton.Content = _window?.WindowState == WindowState.Maximized ? "" : "";
        MaxTip.SetResourceReference(ContentControl.ContentProperty, _window?.WindowState == WindowState.Maximized ? "Window.Restore" : "Window.Maximize");
    }

    private void OnMinimize(object sender, RoutedEventArgs e)
    {
        if (_window is not null)
            SystemCommands.MinimizeWindow(_window);
    }

    private void OnMaximize(object sender, RoutedEventArgs e)
    {
        if (_window is null)
            return;

        if (_window.WindowState == WindowState.Maximized)
            SystemCommands.RestoreWindow(_window);
        else
            SystemCommands.MaximizeWindow(_window);
    }

    private void OnClose(object sender, RoutedEventArgs e) => _window?.Close();
}
