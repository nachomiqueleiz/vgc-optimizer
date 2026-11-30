using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using WinForge.Core.Platform;
using WinForge.Localization;
using WinForge.Services;
using WinForge.ViewModels;
using WinForge.Views;

namespace WinForge;

public partial class MainWindow : Window
{
    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;

        // En pantallas chicas (p. ej. portátiles de 1366×768) el tamaño base no puede ser mayor que la zona de trabajo.
        var area = SystemParameters.WorkArea;
        MinWidth = Math.Min(MinWidth, area.Width);
        MinHeight = Math.Min(MinHeight, area.Height);
        Width = Math.Min(Width, area.Width);
        Height = Math.Min(Height, area.Height);

        SourceInitialized += (_, _) =>
        {
            // Ctrl+K se intercepta en el propio mensaje de Windows: así funciona aunque ningún elemento tenga el foco del teclado
            // (al abrir la app, o después de elegir un resultado del buscador), que es cuando el evento normal de WPF no llega.
            HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(WindowProc);
        };
        Loaded += async (_, _) => await viewModel.InitializeAsync();

        // La bienvenida solo sale la primera vez que la ventana se ve (no si la app arranca oculta en la bandeja).
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is true)
                viewModel.Onboarding.StartIfFirstRun();
        };

        // Minimizar = ocultar en la bandeja (si así se ha elegido en Ajustes).
        StateChanged += (_, _) =>
        {
            // Sin la barra de Windows, al maximizar el marco invisible se sale de la pantalla: se compensa con un margen igual.
            Root.Margin = WindowState == WindowState.Maximized ? new Thickness(MaximizedOverflow()) : new Thickness(0);

            var app = (App)Application.Current;
            if (WindowState == WindowState.Minimized && app.HideOnMinimize)
                app.EnterBackground();
        };
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int index, uint dpi);

    /// <summary>Cuánto se sale cada borde de la pantalla una ventana maximizada sin barra de Windows (marco de ajuste de tamaño + borde de relleno), en unidades de WPF.</summary>
    private double MaximizedOverflow()
    {
        const int SmCxSizeFrame = 32;
        const int SmCxPaddedBorder = 92;
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
        var pixels = GetSystemMetricsForDpi(SmCxSizeFrame, (uint)(dpi.DpiScaleX * 96)) + GetSystemMetricsForDpi(SmCxPaddedBorder, (uint)(dpi.DpiScaleX * 96));
        return pixels / dpi.DpiScaleX;
    }

    /// <summary>Al reabrir desde la bandeja el menú lateral vuelve a mostrarse desde arriba del todo (no donde se había dejado el scroll).</summary>
    public void ScrollMenuToTop()
    {
        NavList.UpdateLayout();
        if (FindScrollViewer(NavList) is { } scroller)
            scroller.ScrollToTop();
    }

    private static System.Windows.Controls.ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is System.Windows.Controls.ScrollViewer viewer)
                return viewer;

            if (FindScrollViewer(child) is { } found)
                return found;
        }

        return null;
    }

    private SearchViewModel? Search => (DataContext as MainViewModel)?.Search;

    // ---------------------------------------------------------------- buscador

    // ---------------------------------------------------------------- sorpresa

    private const int WmChar = 0x0102;
    private const string SecretWord = "mikimaus";
    private readonly System.Text.StringBuilder _typed = new();

    /// <summary>
    /// Easter egg: estando en Home y sin escribir en ningún cuadro de texto ni buscador, al teclear la palabra secreta sale un aviso
    /// de agradecimiento. Se lee del propio mensaje de Windows, así vale aunque ningún elemento tenga el foco.
    /// </summary>
    private void TrackSecretWord(char letter)
    {
        if (DataContext is not MainViewModel { SelectedNav.Key: "Home" } || IsTypingInInput() || !char.IsLetter(letter))
        {
            _typed.Clear();
            return;
        }

        _typed.Append(char.ToLowerInvariant(letter));
        if (_typed.Length > SecretWord.Length)
            _typed.Remove(0, _typed.Length - SecretWord.Length);

        if (_typed.ToString() != SecretWord)
            return;

        _typed.Clear();
        Dispatcher.BeginInvoke(() =>
        {
            var picture = new System.Windows.Media.Imaging.BitmapImage(new Uri("pack://application:,,,/egg.png"));
            Screamer.Play();
            Dialogs.Show(LocalizationManager.T("Egg.Text"), LocalizationManager.T("Egg.Title"), MessageBoxButton.OK, MessageBoxImage.Information, null, picture);
        });
    }

    /// <summary>true si el foco está en algo donde se escribe (cuadro de texto, buscador, lista desplegable editable).</summary>
    private static bool IsTypingInInput() =>
        Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase or System.Windows.Controls.PasswordBox
            or System.Windows.Controls.ComboBox { IsEditable: true };

    private const int WmKeyDown = 0x0100;
    private const int VkK = 0x4B;
    private const int VkShift = 0x10;
    private const int VkControl = 0x11;
    private const int VkMenu = 0x12;

    [DllImport("user32.dll")]
    private static extern short GetKeyState(int virtualKey);

    private static bool IsDown(int virtualKey) => (GetKeyState(virtualKey) & 0x8000) != 0;

    /// <summary>Ctrl+K (sin Shift ni Alt) desde cualquier pantalla lleva el cursor al buscador, tenga o no el foco algún elemento.</summary>
    private IntPtr WindowProc(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == WmChar)
            TrackSecretWord((char)wParam.ToInt32());

        if (message == WmKeyDown && wParam.ToInt32() == VkK && IsDown(VkControl) && !IsDown(VkShift) && !IsDown(VkMenu))
        {
            FocusSearch();
            handled = true;
        }

        return IntPtr.Zero;
    }

    /// <summary>Segunda vía (evento normal de WPF) por si el mensaje de Windows no llegara: ambas llevan al mismo sitio.</summary>
    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.K && (Keyboard.Modifiers & ModifierKeys.Control) != 0 && (Keyboard.Modifiers & (ModifierKeys.Shift | ModifierKeys.Alt)) == 0)
        {
            FocusSearch();
            e.Handled = true;
            return;
        }

        base.OnPreviewKeyDown(e);
    }

    private void FocusSearch()
    {
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;

        SearchBox.Focus();
        Keyboard.Focus(SearchBox);
        SearchBox.SelectAll();
        if (Search is { } search)
            search.IsOpen = true;
    }

    /// <summary>Un clic fuera del buscador y de su panel lo cierra (el panel vive dentro de la ventana, no flota aparte).</summary>
    protected override void OnPreviewMouseDown(MouseButtonEventArgs e)
    {
        if (Search is { IsOpen: true } search
            && e.OriginalSource is DependencyObject source
            && !IsInside(source, SearchBox) && !IsInside(source, ResultsBorder))
        {
            search.IsOpen = false;
            Keyboard.ClearFocus();
        }

        base.OnPreviewMouseDown(e);
    }

    protected override void OnDeactivated(EventArgs e)
    {
        // Al pasar a otra ventana el panel no debe quedarse abierto.
        if (Search is { IsOpen: true } search)
            search.IsOpen = false;

        base.OnDeactivated(e);
    }

    private static bool IsInside(DependencyObject? element, DependencyObject root)
    {
        while (element is not null)
        {
            if (ReferenceEquals(element, root))
                return true;

            // Los elementos de texto (Run) no son visuales: se sube por su árbol lógico.
            element = element is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D
                ? System.Windows.Media.VisualTreeHelper.GetParent(element)
                : LogicalTreeHelper.GetParent(element);
        }

        return false;
    }

    private void OnSearchGotFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (Search is { } search)
            search.IsOpen = true;
    }

    private void OnSearchLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        // Si el foco se pierde porque se está pulsando un resultado, no se cierra antes de registrar el clic.
        if (Search is { } search && !ResultsBorder.IsMouseOver)
            search.IsOpen = false;
    }

    private void OnSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (Search is not { } search)
            return;

        switch (e.Key)
        {
            case Key.Down:
                search.IsOpen = true;
                search.MoveSelection(1);
                e.Handled = true;
                break;
            case Key.Up:
                search.IsOpen = true;
                search.MoveSelection(-1);
                e.Handled = true;
                break;
            case Key.Enter:
                search.OpenSelected();
                Keyboard.ClearFocus();
                e.Handled = true;
                break;
            case Key.Escape:
                search.Close();
                Keyboard.ClearFocus();
                e.Handled = true;
                break;
        }
    }

    private void OnResultClick(object sender, MouseButtonEventArgs e)
    {
        // El clic cae en algún elemento del resultado: se sube hasta encontrar su fila.
        var element = e.OriginalSource as DependencyObject;
        while (element is not null && element is not System.Windows.Controls.ListBoxItem)
            element = System.Windows.Media.VisualTreeHelper.GetParent(element);

        if (element is System.Windows.Controls.ListBoxItem { DataContext: SearchResultItem item } && Search is { } search)
        {
            search.Open(item);
            Keyboard.ClearFocus();
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        var app = (App)Application.Current;
        if (!app.IsExiting && app.HideOnClose)
        {
            // La X no cierra la app: se oculta en la bandeja y sigue trabajando (Ajustes → "Al cerrar la ventana").
            e.Cancel = true;

            // La primera vez se pregunta qué se prefiere (no se abre un cuadro dentro del propio evento de cierre).
            if (!SettingsService.Current.General.CloseChoiceMade)
                Dispatcher.BeginInvoke(AskCloseChoice);
            else
                app.EnterBackground();

            return;
        }

        base.OnClosing(e);
    }

    /// <summary>Primera vez que se pulsa la X: seguir en la bandeja (Timer, Modo Juego, RAM…) o cerrar del todo y detener todo lo que trabaja en vivo.</summary>
    private void AskCloseChoice()
    {
        var app = (App)Application.Current;
        var answer = Dialogs.Show(LocalizationManager.T("Close.Ask"), LocalizationManager.T("Close.Title"), MessageBoxButton.YesNoCancel, MessageBoxImage.Question,
            new Dictionary<MessageBoxResult, string>
            {
                [MessageBoxResult.Yes] = LocalizationManager.T("Close.Background"),
                [MessageBoxResult.No] = LocalizationManager.T("Close.Exit"),
            });

        if (answer == MessageBoxResult.Cancel)
            return;

        SettingsService.Current.General.CloseChoiceMade = true;
        if (answer == MessageBoxResult.Yes)
        {
            SettingsService.Save();
            app.EnterBackground();
            return;
        }

        // Cerrar del todo: se recuerda como preferencia (se puede cambiar en Ajustes) y se detiene todo lo dinámico.
        SettingsService.Current.General.CloseToTray = false;
        SettingsService.Save();
        app.ExitApp();
    }
}
