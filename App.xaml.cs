using System.ComponentModel;
using System.Diagnostics;
using System.Runtime;
using System.Windows;
using System.Windows.Threading;
using WinForge.Core.Common;
using WinForge.Core.Memory;
using WinForge.Core.Platform;
using WinForge.Localization;
using WinForge.Services;
using WinForge.ViewModels;

namespace WinForge;

public partial class App : Application
{
    private const string MutexName = @"Global\VGCOptimizer.SingleInstance";
    private const string ShowEventName = @"Global\VGCOptimizer.ShowWindow";

    // Se mantienen referenciados durante toda la vida del proceso.
    private static Mutex? _singleInstance;
    private EventWaitHandle? _showEvent;
    private RegisteredWaitHandle? _showWait;
    private System.Threading.Timer? _reassertTimer;
    private TrayIcon? _tray;
    private MainViewModel? _viewModel;
    private MainWindow? _window;

    /// <summary>true cuando se ha pedido salir de verdad (menú de la bandeja, cierre de sesión…).</summary>
    public bool IsExiting { get; private set; }

    private bool _hintShown;

    /// <summary>Hay trabajo real en segundo plano (temporizador, RAM automática, Modo Juego o reglas de procesos).</summary>
    public bool BackgroundWorkActive
    {
        get
        {
            var settings = SettingsService.Current;
            return settings.Timer.Enabled || settings.Ram.PeriodicEnabled || settings.Ram.SmartEnabled
                   || settings.GameMode.Enabled || settings.Processes.Rules.Any(r => r.Enabled) || settings.Processes.BalanceEnabled
                   || settings.Vibrance.GlobalEnabled || settings.Vibrance.Apps.Any(a => a.Enabled)
                   || settings.Overlay.Enabled || settings.Crosshair.Enabled;
        }
    }

    /// <summary>La X oculta la ventana en la bandeja (Ajustes → "Al cerrar la ventana").</summary>
    public bool HideOnClose => SettingsService.Current.General.CloseToTray;

    /// <summary>Minimizar oculta la ventana en la bandeja (Ajustes → "Al minimizar").</summary>
    public bool HideOnMinimize => SettingsService.Current.General.MinimizeToTray;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var startHidden = e.Args.Contains(AutoStart.BackgroundArgument);

        // Opciones para el instalador: crear o quitar la tarea de inicio automático y salir sin abrir la ventana.
        if (e.Args.Contains(AutoStart.InstallArgument) || e.Args.Contains(AutoStart.RemoveArgument))
        {
            try
            {
                if (e.Args.Contains(AutoStart.InstallArgument))
                    AutoStart.Enable();
                else
                    AutoStart.Disable();
            }
            catch (Exception)
            {
                // El instalador no debe fallar por esto: el usuario puede activarlo después desde Ajustes.
            }

            Shutdown();
            return;
        }

        // Opción para el instalador: dejar el contador de FPS (PresentMon, ya descargado y verificado por el asistente) y activar el overlay.
        var presentMonIndex = Array.IndexOf(e.Args, "--install-presentmon");
        if (presentMonIndex >= 0 && presentMonIndex + 1 < e.Args.Length)
        {
            try
            {
                if (WinForge.Core.Overlay.FrameMonitor.InstallFromFile(e.Args[presentMonIndex + 1]))
                {
                    SettingsService.Load();
                    SettingsService.Current.Overlay.Enabled = true;
                    SettingsService.Save();
                }
            }
            catch (Exception)
            {
                // El instalador no debe fallar por esto: se puede instalar después desde la pantalla Overlay.
            }

            Shutdown();
            return;
        }

        // "Abrir siempre como administrador": se sincroniza la marca del .exe con el ajuste y, si esta copia arrancó sin
        // elevar, se reinicia con permisos antes de crear nada (así no choca con el control de instancia única).
        SettingsService.Load();
        if (!e.Args.Contains(AdminLaunch.NoElevateArgument))
        {
            var alwaysAdmin = SettingsService.Current.General.AlwaysRunAsAdmin;
            AdminLaunch.Apply(alwaysAdmin);
            if (alwaysAdmin && !SystemMetrics.IsElevated && AdminLaunch.TryRestartElevated(e.Args))
            {
                Shutdown();
                return;
            }
        }

        bool createdNew;
        try
        {
            _singleInstance = new Mutex(initiallyOwned: true, MutexName, out createdNew);
            _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        }
        catch (UnauthorizedAccessException)
        {
            // Ya hay una copia abierta con permisos de administrador y esta, sin permisos, no puede ni avisarla.
            var spanish = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "es";
            MessageBox.Show(
                spanish
                    ? "VGC Optimizer ya está abierto como administrador (mira el icono de la bandeja del sistema). Ábrelo desde ahí o ciérralo antes de abrir otra copia."
                    : "VGC Optimizer is already running as administrator (check the system tray icon). Open it from there or close it before starting another copy.",
                "VGC Optimizer", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        if (!createdNew)
        {
            // Ya hay una instancia (probablemente en la bandeja): se le pide que muestre su ventana y esta se cierra.
            if (!startHidden)
                _showEvent.Set();

            Shutdown();
            return;
        }

        SessionEnding += (_, _) => IsExiting = true;
        DispatcherUnhandledException += (_, args) =>
        {
            ChangeLog.Error(args.Exception.ToString());
            WinForge.Views.Dialogs.Show(args.Exception.Message, LocalizationManager.T("Common.Error"),
                MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };

        SettingsService.Load();
        LocalizationManager.Initialize(SettingsService.Current.Language);
        AccentTheme.Apply(SettingsService.Current.General.Accent);

#if DEBUG
        foreach (var problem in LocalizationManager.ValidateParity())
            Debug.WriteLine($"[i18n] {problem}");
#endif

        ChangeLog.Load();
        StartTimerResolution();

        _viewModel = new MainViewModel();
        _window = new MainWindow(_viewModel);
        _window.Closed += (_, _) => Shutdown();
        MainWindow = _window;

        _tray = new TrayIcon();
        _tray.OpenRequested += () => Dispatcher.InvokeAsync(LeaveBackground);
        _tray.ExitRequested += () => Dispatcher.InvokeAsync(ExitApp);
        UpdateTray();
        LocalizationManager.LanguageChanged += (_, _) => UpdateTray();
        _viewModel.Timer.PropertyChanged += (_, _) => UpdateTray();

        // Otra instancia lanzada por el usuario nos pide mostrar la ventana.
        _showWait = ThreadPool.RegisterWaitForSingleObject(
            _showEvent, (_, _) => Dispatcher.InvokeAsync(LeaveBackground), null, Timeout.Infinite, executeOnlyOnce: false);

        if (startHidden && BackgroundWorkActive)
        {
            _viewModel.SetBackground(true);
            Dispatcher.InvokeAsync(TrimMemory, DispatcherPriority.ApplicationIdle);
        }
        else
        {
            _window.Show();
        }
    }

    /// <summary>
    /// Aplica la resolución guardada al arrancar y la vigila cada 5 s contra lo que Windows usa de verdad: si algo la degrada
    /// (otro programa, suspensión…) la reaplica y lo deja anotado en el registro. Es una sola consulta al sistema por vuelta.
    /// </summary>
    private void StartTimerResolution()
    {
        // Sin esto Windows 11 ignora la petición en cuanto la ventana se minimiza u oculta.
        if (!TimerResolution.OptOutOfTimerThrottling())
            ChangeLog.Warning("Could not exclude this process from Windows power throttling: the timer resolution may be ignored while the window is hidden.");

        TimerService.Warning += ChangeLog.Warning;

        var timer = SettingsService.Current.Timer;
        if (timer.Enabled)
            TimerService.Hold(timer.TargetMs <= 0 ? TimerResolution.Query().FinestMs : timer.TargetMs);

        var wasInEffect = TimerService.GetHealth().InEffect;
        _reassertTimer = new System.Threading.Timer(_ =>
        {
            var reapplied = TimerService.Reassert();
            var inEffect = TimerService.GetHealth().InEffect;
            if (reapplied || inEffect != wasInEffect)
            {
                wasInEffect = inEffect;
                Dispatcher.InvokeAsync(UpdateTray);
            }
        }, null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
    }

    // --------------------------------------------------------- segundo plano

    /// <summary>Oculta la ventana en la bandeja: se paran los sondeos de la interfaz y se libera memoria.</summary>
    public void EnterBackground()
    {
        if (_window is null || IsExiting)
            return;

        _viewModel?.SetBackground(true);
        _window.Hide();
        Dispatcher.InvokeAsync(TrimMemory, DispatcherPriority.ApplicationIdle);

        // Una sola vez por sesión: avisa de dónde ha ido la ventana, para que nadie crea que se ha cerrado.
        if (!_hintShown)
        {
            _hintShown = true;
            _tray?.ShowHint(LocalizationManager.T("Tray.HintTitle"), LocalizationManager.T("Tray.HintText"));
        }
    }

    public void LeaveBackground()
    {
        if (_window is null || IsExiting)
            return;

        // Al volver desde la bandeja siempre se abre en Home (si la ventana ya estaba a la vista no se mueve de donde estaba).
        var wasHidden = !_window.IsVisible || _window.WindowState == WindowState.Minimized;

        // Primero se cambia de pantalla (aún en segundo plano) para no reactivar un instante la que se dejó abierta.
        if (wasHidden)
            _viewModel?.GoHome();

        _viewModel?.SetBackground(false);

        _window.WindowState = WindowState.Normal;
        _window.Show();
        if (wasHidden)
            Dispatcher.InvokeAsync(_window.ScrollMenuToTop, DispatcherPriority.Loaded);

        _window.Activate();
    }

    /// <summary>Botón "Reiniciar como administrador" del aviso: lanza otra copia elevada y cierra esta si se concede el permiso.</summary>
    public void RestartAsAdmin()
    {
        if (AdminLaunch.TryRestartElevated(Environment.GetCommandLineArgs().Skip(1)))
            ExitApp();
    }

    public void ExitApp()
    {
        if (IsExiting)
            return;

        IsExiting = true;
        Shutdown();
    }

    private void UpdateTray()
    {
        if (_tray is null)
            return;

        // El tooltip dice lo que Windows usa de verdad, no solo lo que se pidió.
        var health = TimerService.GetHealth();
        var tooltip = health.Holding
            ? health.InEffect
                ? $"VGC Optimizer · Timer {health.SystemMs:0.0000} ms ✓"
                : $"VGC Optimizer · Timer ✗ {health.SystemMs:0.0000} ms"
            : "VGC Optimizer";

        _tray.SetTexts(LocalizationManager.T("Tray.Open"), LocalizationManager.T("Tray.Exit"), tooltip);
    }

    /// <summary>Recoge basura y devuelve a Windows toda la memoria que la app no necesita mientras está oculta.</summary>
    private static void TrimMemory()
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        MemoryNative.EmptyWorkingSet(MemoryNative.GetCurrentProcess());
    }

    protected override void OnExit(ExitEventArgs e)
    {
        IsExiting = true;

        _showWait?.Unregister(null);
        _reassertTimer?.Dispose();
        TimerService.Release();
        _tray?.Dispose();
        _viewModel?.Dispose();
        _showEvent?.Dispose();

        try
        {
            _singleInstance?.ReleaseMutex();
        }
        catch (ApplicationException)
        {
            // El mutex no pertenecía a esta instancia (la segunda instancia sale sin haberlo adquirido).
        }

        _singleInstance?.Dispose();
        base.OnExit(e);
    }
}
