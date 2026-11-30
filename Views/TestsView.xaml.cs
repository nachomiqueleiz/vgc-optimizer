using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using WinForge.Core.Diagnostics;
using WinForge.ViewModels;

namespace WinForge.Views;

public partial class TestsView : UserControl
{
    private HwndSource? _source;
    private TestsViewModel? _vm;

    public TestsView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += (_, _) => _source?.RemoveHook(Hook);
        PreviewKeyDown += (_, e) => OnKey(e, down: true);
        PreviewKeyUp += (_, e) => OnKey(e, down: false);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _vm = DataContext as TestsViewModel;
        if (_vm is null)
            return;

        // El ratón en bruto llega como mensajes WM_INPUT a la ventana: se engancha un gancho y se registra la entrada.
        _source = (HwndSource?)PresentationSource.FromVisual(this);
        if (_source is not null)
        {
            _vm.Mouse ??= new RawMouse(_source.Handle);
            _source.AddHook(Hook);
            _vm.SyncMouse();
        }

        _vm.PropertyChanged -= OnVmChanged;
        _vm.PropertyChanged += OnVmChanged;
    }

    private IntPtr Hook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        _vm?.Mouse?.OnMessage(message, lParam);
        return IntPtr.Zero;
    }

    private void OnVmChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        // Los puntos de los sticks se mueven con cada lectura del mando.
        if (_vm is null || !_vm.ShowGamepad || !_vm.PadConnected)
            return;

        Canvas.SetLeft(LeftDot, 45 + (_vm.LeftStickX - 0.5) * 90);
        Canvas.SetTop(LeftDot, 45 + (_vm.LeftStickY - 0.5) * 90);
        Canvas.SetLeft(RightDot, 45 + (_vm.RightStickX - 0.5) * 90);
        Canvas.SetTop(RightDot, 45 + (_vm.RightStickY - 0.5) * 90);
    }

    private void OnClickArea(object sender, MouseButtonEventArgs e) => _vm?.RegisterClick();

    private void OnKeysAreaClick(object sender, MouseButtonEventArgs e) => KeysArea.Focus();

    private void OnReflexArea(object sender, MouseButtonEventArgs e) => _vm?.ReflexClickCommand.Execute(null);

    private void OnKey(KeyEventArgs e, bool down)
    {
        if (_vm is null || !_vm.ShowKeyboard)
            return;

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (down)
            _vm.KeyDown(key.ToString());
        else
            _vm.KeyUp(key.ToString());

        // Mientras se prueba no deben saltar atajos (Alt abre el menú del sistema, F10…).
        e.Handled = true;
    }
}
