using CommunityToolkit.Mvvm.Input;
using System.Collections.ObjectModel;
using WinForge.Core.Diagnostics;
using WinForge.Core.Display;
using WinForge.Core.GameMode;
using WinForge.Core.Platform;
using WinForge.Core.Profiles;
using WinForge.Core.Rules;
using WinForge.Core.Tweaks;
using WinForge.Services;

namespace WinForge.ViewModels;

/// <summary>Una pantalla de la app (una pestaña dentro de un grupo de la barra lateral).</summary>
public sealed class NavItem : LocalizedObject
{
    public NavItem(string key, string glyph, object? viewModel)
    {
        Key = key;
        Glyph = glyph;
        ViewModel = viewModel;
    }

    public string Key { get; }

    /// <summary>Carácter de Segoe Fluent Icons / Segoe MDL2 Assets.</summary>
    public string Glyph { get; }

    public object? ViewModel { get; }

    /// <summary>El grupo de la barra lateral que la contiene (lo asigna <see cref="HubViewModel"/>).</summary>
    public HubViewModel? Hub { get; internal set; }

    public string Title => T($"Nav.{Key}");

    /// <summary>Una frase que dice para qué sirve la sección (tooltip de la pestaña y texto de los resultados de búsqueda).</summary>
    public string Description => T($"Nav.{Key}.Desc");
}

/// <summary>Una fila del menú clásico: el nombre de una sección (no se pulsa) o una pantalla.</summary>
public sealed class ClassicEntry : LocalizedObject
{
    private readonly HubViewModel _hub;

    public ClassicEntry(HubViewModel hub, NavItem? page)
    {
        _hub = hub;
        Page = page;
    }

    public NavItem? Page { get; }
    public bool IsHeader => Page is null;
    public bool IsItem => Page is not null;
    public string Glyph => Page?.Glyph ?? string.Empty;
    public string Title => Page?.Title ?? _hub.Title.ToUpperInvariant();
    public string Description => Page?.Description ?? string.Empty;
}

/// <summary>
/// Una entrada de la barra lateral. Agrupa varias pantallas relacionadas que se eligen con pestañas arriba,
/// para que el menú tenga media docena de entradas en vez de casi treinta.
/// </summary>
public sealed class HubViewModel : LocalizedObject
{
    private NavItem _selectedPage;

    public HubViewModel(string key, string glyph, params NavItem[] pages)
    {
        Key = key;
        Glyph = glyph;
        Pages = new ObservableCollection<NavItem>(pages);
        foreach (var page in pages)
            page.Hub = this;
        _selectedPage = pages[0];

        // En el menú clásico cada pantalla está en la lista y no hacen falta las pestañas.
        UiPreferences.Instance.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(UiPreferences.CompactMenu))
                OnPropertyChanged(nameof(ShowTabs));
        };
    }

    public string Key { get; }
    public string Glyph { get; }
    public ObservableCollection<NavItem> Pages { get; }
    public bool ShowTabs => Pages.Count > 1 && UiPreferences.Instance.CompactMenu;
    public string Title => T($"Hub.{Key}");
    public string Description => T($"Hub.{Key}.Desc");

    /// <summary>Avisa a la ventana principal de que cambió la pestaña (para activar los sondeos y cargar datos).</summary>
    public Action<HubViewModel>? PageChanged { get; set; }

    public NavItem SelectedPage
    {
        get => _selectedPage;
        set
        {
            // El ListBox envía null al refrescar.
            if (value is not null && SetProperty(ref _selectedPage, value))
            {
                OnPropertyChanged(nameof(CurrentViewModel));
                PageChanged?.Invoke(this);
            }
        }
    }

    public object? CurrentViewModel => _selectedPage.ViewModel;
}
public sealed class MainViewModel : LocalizedObject, IDisposable
{
    private readonly RamAutomationService _ramService;
    private readonly GameModeService _gameMode;
    private readonly ProcessRulesService _rules;
    private readonly VibranceService _vibrance;
    private readonly OverlayService _overlay;
    private readonly CrosshairService _crosshair;
    private readonly StutterRecorder _stutter;
    private readonly MonitorViewModel _monitor;
    private HubViewModel _selectedHub = null!;
    private bool _background;

    public MainViewModel()
    {
        var tweakService = new TweakService();
        _ramService = new RamAutomationService();
        _gameMode = new GameModeService(_ramService);
        _rules = new ProcessRulesService();
        _vibrance = new VibranceService();
        _overlay = new OverlayService();
        _crosshair = new CrosshairService();

        Language = new LanguageSelector();
        Tweaks = new TweaksViewModel(tweakService);
        Dashboard = new DashboardViewModel(Tweaks);
        Ram = new RamViewModel(_ramService);
        Timer = new TimerViewModel(Tweaks);
        var profileService = new ProfileService(tweakService, _ramService);
        Profiles = new ProfilesViewModel(profileService, Tweaks, Ram);

        // Los perfiles también se pueden elegir desde Tweaks, como borrador que se revisa cambio a cambio.
        Tweaks.AttachProfiles(profileService);
        Tweaks.RamSettingsApplied = Ram.ReloadFromSettings;
        GameMode = new GameModeViewModel(_gameMode);
        Processes = new ProcessesViewModel(_rules);
        Vibrance = new VibranceViewModel(_vibrance);
        Overlay = new OverlayViewModel(_overlay, () => Settings.RestartAsAdminCommand.Execute(null));
        Crosshair = new CrosshairViewModel(_crosshair);
        Startup = new StartupViewModel();
        Network = new NetworkViewModel();
        Drivers = new DriversViewModel(Tweaks);
        Repair = new RepairViewModel(() => Settings.RestartAsAdminCommand.Execute(null));
        Check = new CheckViewModel(Tweaks);
        Catalog = new CatalogViewModel();
        AppTuning = new AppTuningViewModel();
        Tests = new TestsViewModel();
        _stutter = new StutterRecorder();
        Stutter = new StutterViewModel(_stutter);
        Power = new PowerViewModel();
        Cleaner = new CleanerViewModel();
        DiskAnalyzer = new DiskAnalyzerViewModel();
        Apps = new AppsViewModel();
        _monitor = new MonitorViewModel();
        Monitor = _monitor;
        Onboarding = new OnboardingViewModel(Profiles);
        Update = new UpdateViewModel();
        Settings = new SettingsViewModel(Language, Update, Onboarding);
        Home = new HomeViewModel(this); // al final: lee de todas las demás pestañas

        var home = new HubViewModel("Home", "\uE80F", new NavItem("Home", "\uE80F", Home));
        Hubs = new ObservableCollection<HubViewModel>
        {
            home,
            new HubViewModel("System", "\uE9D9",
                new NavItem("Dashboard", "\uE9D5", Dashboard),
                new NavItem("Monitor", "\uE9D9", Monitor),
                new NavItem("Check", "\uE73E", Check),
                new NavItem("Tests", "\uE9F9", Tests),
                new NavItem("Stutter", "\uE823", Stutter)),
            new HubViewModel("Games", "\uE7FC",
                new NavItem("GameMode", "\uE7FC", GameMode),
                new NavItem("Vibrance", "\uE790", Vibrance),
                new NavItem("Overlay", "\uE9E9", Overlay),
                new NavItem("Crosshair", "\uE81D", Crosshair),
                new NavItem("Timer", "\uE916", Timer),
                new NavItem("Network", "\uE839", Network)),
            new HubViewModel("Performance", "\uE945",
                new NavItem("Tweaks", "\uE90F", Tweaks),
                new NavItem("Profiles", "\uE716", Profiles),
                new NavItem("Power", "\uE945", Power),
                new NavItem("Ram", "\uE964", Ram),
                new NavItem("Processes", "\uE950", Processes),
                new NavItem("Startup", "\uE7E8", Startup),
                new NavItem("AppTuning", "\uECAA", AppTuning)),
            new HubViewModel("Tools", "\uE90F",
                new NavItem("Drivers", "\uE772", Drivers),
                new NavItem("Repair", "\uE9F5", Repair),
                new NavItem("Cleaner", "\uE74D", Cleaner),
                new NavItem("DiskAnalyzer", "\uE9D2", DiskAnalyzer),
                new NavItem("Apps", "\uE71D", Apps),
                new NavItem("Catalog", "\uE896", Catalog)),
        };
        SettingsHub = new HubViewModel("Settings", "\uE713", new NavItem("Settings", "\uE713", Settings));

        ClassicEntries = new ObservableCollection<ClassicEntry>();
        foreach (var hub in Hubs)
        {
            if (hub.Pages.Count > 1)
                ClassicEntries.Add(new ClassicEntry(hub, null));
            foreach (var page in hub.Pages)
                ClassicEntries.Add(new ClassicEntry(hub, page));
        }

        UiPreferences.Instance.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(UiPreferences.CompactMenu))
            {
                OnPropertyChanged(nameof(CompactMenu));
                OnPropertyChanged(nameof(ClassicMenu));
                OnPropertyChanged(nameof(SelectedClassic));
            }
        };

        var allHubs = Hubs.Append(SettingsHub).ToList();
        NavItems = new ObservableCollection<NavItem>(allHubs.SelectMany(h => h.Pages));
        foreach (var hub in allHubs)
            hub.PageChanged = OnHubPageChanged;
        Search = new SearchViewModel(this);

        _selectedHub = home;
        Navigator.Go = Navigate;

        // Restaura lo que estaba activo en la sesión anterior.
        _gameMode.RecoverSuspended();
        _ramService.Apply(SettingsService.Current.Ram);
        _gameMode.Apply(SettingsService.Current.GameMode);
        _rules.Apply(SettingsService.Current.Processes);
        _vibrance.Apply(SettingsService.Current.Vibrance);
        _overlay.Apply();
        _crosshair.Apply();
        if (SettingsService.Current.Stutter.Enabled)
            _stutter.Start(SettingsService.Current.Stutter.ThresholdMs);
        _ = Update.AutoCheckAsync();

        UpdateActive();
    }

    public LanguageSelector Language { get; }
    public SearchViewModel Search { get; }
    public HomeViewModel Home { get; }
    public OnboardingViewModel Onboarding { get; }
    public DashboardViewModel Dashboard { get; }
    public TweaksViewModel Tweaks { get; }
    public RamViewModel Ram { get; }
    public TimerViewModel Timer { get; }
    public ProfilesViewModel Profiles { get; }
    public GameModeViewModel GameMode { get; }
    public ProcessesViewModel Processes { get; }
    public VibranceViewModel Vibrance { get; }
    public OverlayViewModel Overlay { get; }
    public CrosshairViewModel Crosshair { get; }
    public StartupViewModel Startup { get; }
    public NetworkViewModel Network { get; }
    public DriversViewModel Drivers { get; }
    public RepairViewModel Repair { get; }
    public CheckViewModel Check { get; }
    public CatalogViewModel Catalog { get; }
    public AppTuningViewModel AppTuning { get; }
    public TestsViewModel Tests { get; }
    public StutterViewModel Stutter { get; }
    public PowerViewModel Power { get; }
    public CleanerViewModel Cleaner { get; }
    public DiskAnalyzerViewModel DiskAnalyzer { get; }
    public AppsViewModel Apps { get; }
    public MonitorViewModel Monitor { get; }
    public SettingsViewModel Settings { get; }
    public UpdateViewModel Update { get; }

    /// <summary>Las pantallas sueltas, para el buscador, los atajos de Home y el recorrido.</summary>
    public ObservableCollection<NavItem> NavItems { get; }

    /// <summary>Las entradas de la barra lateral (Ajustes va aparte, fijo en el pie).</summary>
    public ObservableCollection<HubViewModel> Hubs { get; }

    public HubViewModel SettingsHub { get; }

    /// <summary>Menú clásico: todas las pantallas en una lista con el nombre de cada sección.</summary>
    public ObservableCollection<ClassicEntry> ClassicEntries { get; }

    public bool CompactMenu => UiPreferences.Instance.CompactMenu;
    public bool ClassicMenu => !UiPreferences.Instance.CompactMenu;

    public ClassicEntry? SelectedClassic
    {
        get => ClassicEntries.FirstOrDefault(e => e.Page is not null && ReferenceEquals(e.Page, SelectedNav));
        set
        {
            // Las secciones (encabezados) no se eligen y el ListBox envía null al refrescar.
            if (value?.Page is { } page && !ReferenceEquals(page, SelectedNav))
                Navigator.Go?.Invoke(page.Key);
        }
    }

    public HubViewModel SelectedHub
    {
        get => _selectedHub;
        set
        {
            // El ListBox envía null al refrescar o cuando se elige Ajustes (que no está en su lista).
            if (value is not null && SetProperty(ref _selectedHub, value))
            {
                OnPropertyChanged(nameof(CurrentViewModel));
                OnPropertyChanged(nameof(SelectedMainHub));
                OnPropertyChanged(nameof(IsSettingsSelected));
                OnCurrentPageChanged();
            }
        }
    }

    /// <summary>La sección marcada en la lista del menú compacto (ninguna si se está en Ajustes, que va aparte).</summary>
    public HubViewModel? SelectedMainHub
    {
        get => Hubs.Contains(_selectedHub) ? _selectedHub : null;
        set
        {
            if (value is not null)
                SelectedHub = value;
        }
    }

    /// <summary>La pantalla que se está viendo.</summary>
    public NavItem SelectedNav => _selectedHub.SelectedPage;

    public object? CurrentViewModel => _selectedHub;

    public bool IsSettingsSelected => ReferenceEquals(_selectedHub, SettingsHub);

    public RelayCommand OpenSettingsCommand => _openSettings ??= new RelayCommand(() => SelectedHub = SettingsHub);
    private RelayCommand? _openSettings;

    private void OnHubPageChanged(HubViewModel hub)
    {
        if (ReferenceEquals(hub, _selectedHub))
            OnCurrentPageChanged();
    }

    private void OnCurrentPageChanged()
    {
        OnPropertyChanged(nameof(SelectedNav));
        OnPropertyChanged(nameof(SelectedClassic));
        UpdateActive();
        LoadOnFirstVisit(SelectedNav.ViewModel);
    }
    public bool IsElevated => SystemMetrics.IsElevated;

    private void Navigate(string key)
    {
        var target = NavItems.FirstOrDefault(n => n.Key == key);
        if (target?.Hub is not { } hub)
            return;

        hub.SelectedPage = target;
        SelectedHub = hub;
    }

    /// <summary>Lleva a Home (al reabrir la ventana desde la bandeja) y cierra el buscador si había quedado abierto.</summary>
    public void GoHome()
    {
        Search.Close();
        Navigate("Home");
    }

    /// <summary>Primer escaneo del estado real del sistema (se llama tras mostrar la ventana).</summary>
    public Task InitializeAsync() => Tweaks.ScanAsync();

    /// <summary>
    /// Con la ventana oculta en la bandeja se paran todos los sondeos de la interfaz: solo siguen vivos los trabajos
    /// reales (temporizador, limpieza de RAM, Modo Juego, reglas de procesos).
    /// </summary>
    public void SetBackground(bool background)
    {
        _background = background;
        UpdateActive();
    }

    /// <summary>Solo la pestaña visible (y solo con la ventana a la vista) muestrea sensores, procesos o red.</summary>
    private void UpdateActive()
    {
        foreach (var item in NavItems)
        {
            if (item.ViewModel is IActivatable activatable)
            {
                // Home enseña los medidores del panel, así que el panel muestrea también mientras Home está a la vista.
                var visible = ReferenceEquals(item, SelectedNav) || (item.ViewModel is DashboardViewModel && SelectedNav.Key == "Home");
                activatable.SetActive(!_background && visible);
            }
        }
    }

    /// <summary>Las pestañas que cargan datos pesados (lanzan procesos) lo hacen la primera vez que se abren.</summary>
    private void LoadOnFirstVisit(object? viewModel)
    {
        switch (viewModel)
        {
            case StartupViewModel { Items.Count: 0, IsLoading: false } startup:
                _ = startup.LoadAsync();
                break;
            case CleanerViewModel { IsBusy: false } cleaner when cleaner.Items.All(i => i.Scan is null):
                _ = cleaner.ScanAsync();
                break;
            case AppsViewModel { IsLoaded: false, IsBusy: false } apps:
                _ = apps.LoadAsync();
                break;
            case DriversViewModel drivers:
                _ = drivers.EnsureVendorAsync();
                break;
            case CheckViewModel check:
                _ = check.EnsureRunAsync();
                break;
            case CatalogViewModel catalog:
                _ = catalog.EnsureLoadedAsync();
                break;
        }
    }

    public void Dispose()
    {
        Navigator.Go = null;
        _monitor.Dispose();
        _gameMode.Dispose();
        _rules.Dispose();
        _vibrance.Dispose();
        _overlay.Dispose();
        _crosshair.Dispose();
        _stutter.Dispose();
        _ramService.Dispose();
    }
}
