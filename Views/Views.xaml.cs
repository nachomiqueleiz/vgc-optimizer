using System.Windows.Controls;

namespace WinForge.Views;

public partial class DashboardView : UserControl
{
    public DashboardView() => InitializeComponent();
}

public partial class TweaksView : UserControl
{
    public TweaksView()
    {
        InitializeComponent();

        // La lista de perfiles se vuelve a leer al entrar (por si se creó o editó alguno en la pestaña Perfiles).
        Loaded += (_, _) => (DataContext as ViewModels.TweaksViewModel)?.RefreshProfiles();
    }
}

public partial class RamView : UserControl
{
    public RamView() => InitializeComponent();
}

public partial class DiskAnalyzerView : UserControl
{
    public DiskAnalyzerView() => InitializeComponent();

    // Doble clic en una fila del árbol = desplegar o contraer la carpeta (como en TreeSize / el Explorador).
    private void OnRowDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (FolderList.SelectedItem is ViewModels.TreeRow { IsExpandable: true } row)
            row.ToggleCommand.Execute(null);
    }
}

public partial class HomeView : UserControl
{
    public HomeView() => InitializeComponent();
}

public partial class GameModeView : UserControl
{
    public GameModeView()
    {
        InitializeComponent();
        PopularBox.ItemsSource = ViewModels.GameModeViewModel.Popular;
    }

    // La lista de programas abiertos se carga al desplegarla (siempre actual y sin coste si no se usa).
    private async void OnRunningOpened(object? sender, EventArgs e)
    {
        if (DataContext is ViewModels.GameModeViewModel vm)
            await vm.LoadRunningAsync();
    }
}

public partial class ProcessesView : UserControl
{
    private ViewModels.ProcessesViewModel? _subscribed;

    public ProcessesView()
    {
        InitializeComponent();

        // El view-model vive más que la vista (se crea otra cada vez que se entra en la pestaña): se engancha al cargar y se suelta al salir.
        Loaded += (_, _) =>
        {
            if (DataContext is ViewModels.ProcessesViewModel vm && !ReferenceEquals(_subscribed, vm))
            {
                _subscribed = vm;
                vm.RuleFormRequested += OnRuleFormRequested;
            }
        };

        Unloaded += (_, _) =>
        {
            if (_subscribed is not null)
                _subscribed.RuleFormRequested -= OnRuleFormRequested;

            _subscribed = null;
        };
    }

    /// <summary>"Crear regla" en un proceso: sube suavemente hasta el formulario y lo destaca un momento para que se vea qué toca hacer.</summary>
    private void OnRuleFormRequested()
    {
        SmoothScroll.ScrollTo(Scroller, RuleForm, margin: 24);

        var pulse = new System.Windows.Media.Animation.DoubleAnimationUsingKeyFrames();
        pulse.KeyFrames.Add(new System.Windows.Media.Animation.LinearDoubleKeyFrame(0, TimeSpan.Zero));
        pulse.KeyFrames.Add(new System.Windows.Media.Animation.LinearDoubleKeyFrame(1, TimeSpan.FromMilliseconds(500)));
        pulse.KeyFrames.Add(new System.Windows.Media.Animation.LinearDoubleKeyFrame(1, TimeSpan.FromMilliseconds(1100)));
        pulse.KeyFrames.Add(new System.Windows.Media.Animation.LinearDoubleKeyFrame(0, TimeSpan.FromMilliseconds(2000)));
        RuleFormFlash.BeginAnimation(OpacityProperty, pulse);
    }
}

public partial class StartupView : UserControl
{
    public StartupView() => InitializeComponent();
}

public partial class NetworkView : UserControl
{
    public NetworkView() => InitializeComponent();
}

public partial class CleanerView : UserControl
{
    public CleanerView() => InitializeComponent();
}

public partial class AppsView : UserControl
{
    public AppsView() => InitializeComponent();
}

public partial class OverlayView : UserControl
{
    public OverlayView() => InitializeComponent();
}

public partial class OverlayPanel : UserControl
{
    public OverlayPanel() => InitializeComponent();
}

public partial class AppTuningView : UserControl
{
    public AppTuningView() => InitializeComponent();
}

public partial class CrosshairView : UserControl
{
    public CrosshairView() => InitializeComponent();
}

public partial class CatalogView : UserControl
{
    public CatalogView() => InitializeComponent();
}

public partial class CheckView : UserControl
{
    public CheckView() => InitializeComponent();
}

public partial class RepairView : UserControl
{
    public RepairView() => InitializeComponent();
}

public partial class DriversView : UserControl
{
    public DriversView() => InitializeComponent();
}

public partial class MonitorView : UserControl
{
    public MonitorView() => InitializeComponent();
}

public partial class VibranceView : UserControl
{
    public VibranceView() => InitializeComponent();

    // La lista de programas abiertos se carga al desplegarla (siempre actual y sin coste si no se usa).
    private async void OnRunningOpened(object? sender, EventArgs e)
    {
        if (DataContext is ViewModels.VibranceViewModel vm)
            await vm.LoadRunningAsync();
    }
}

public partial class PowerView : UserControl
{
    public PowerView() => InitializeComponent();
}

public partial class TimerView : UserControl
{
    public TimerView() => InitializeComponent();
}

public partial class ProfilesView : UserControl
{
    public ProfilesView()
    {
        InitializeComponent();

        // El perfil aplicado puede haber cambiado desde Tweaks mientras esta pantalla no estaba a la vista.
        Loaded += (_, _) => (DataContext as ViewModels.ProfilesViewModel)?.RefreshActive();
    }
}

public partial class SettingsView : UserControl
{
    public SettingsView() => InitializeComponent();
}
