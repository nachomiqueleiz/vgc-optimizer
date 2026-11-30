using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using WinForge.Core.Platform;

namespace WinForge.ViewModels;

public enum CostLevel
{
    None,
    Low,
    Medium,
}

/// <summary>
/// Una función de la app en la pantalla Home: interruptor on/off, resumen de su configuración actual, consumo estimado
/// y botón para ir a configurarla. El interruptor llama a la misma propiedad que usa la pestaña de la función, por lo
/// que la configuración (que ya se guarda sola) se conserva y solo se enciende o apaga.
/// </summary>
public sealed class FeatureCard : LocalizedObject
{
    private readonly Func<bool> _isOn;
    private readonly Action<bool>? _setOn;
    private readonly Func<bool> _canToggle;
    private readonly Func<string> _summary;
    private readonly Func<string>? _error;

    public FeatureCard(string key, string glyph, string navKey, CostLevel cost, Func<bool> isOn, Action<bool>? setOn, Func<string> summary,
        Func<bool>? canToggle = null, bool inBulk = true, Func<string>? error = null)
    {
        _error = error;
        InBulk = inBulk;
        Key = key;
        Glyph = glyph;
        NavKey = navKey;
        Cost = cost;
        _isOn = isOn;
        _setOn = setOn;
        _summary = summary;
        _canToggle = canToggle ?? (() => true);
        OpenCommand = new RelayCommand(() => Navigator.Go?.Invoke(navKey));
    }

    /// <summary>false para funciones que cambian algo visible (el color de la pantalla): no se tocan con "Activar todo".</summary>
    public bool InBulk { get; }

    public string Key { get; }
    public string Glyph { get; }
    public string NavKey { get; }
    public CostLevel Cost { get; }
    public RelayCommand OpenCommand { get; }

    public string Title => T($"Home.{Key}.Title");
    public string Description => T($"Home.{Key}.Desc");
    public string Summary => _summary();

    /// <summary>Si el interruptor falló (p. ej. falta de permisos), el motivo se ve aquí mismo en rojo.</summary>
    public string Error => _error?.Invoke() ?? string.Empty;

    public string CostText => $"{T("Home.Cost")}: {T($"Home.Cost.{Cost}")}";

    /// <summary>Las tarjetas informativas (p. ej. Tweaks) no tienen interruptor.</summary>
    public bool HasToggle => _setOn is not null;

    public bool CanToggle => _setOn is not null && _canToggle();

    public bool IsOn
    {
        get => _isOn();
        set
        {
            if (_setOn is null || value == _isOn())
                return;

            _setOn(value);
            OnPropertyChanged(string.Empty);
        }
    }

    public string StatusText => !HasToggle ? string.Empty : IsOn ? T("Home.On") : T("Home.Off");

    public void Refresh() => OnPropertyChanged(string.Empty);
}

/// <summary>Tarjeta de "¿Qué quieres hacer?": un objetivo en lenguaje normal que lleva a la función que lo resuelve.</summary>
public sealed class GoalTile : LocalizedObject
{
    private readonly MainViewModel _main;

    public GoalTile(Goal goal, MainViewModel main)
    {
        Goal = goal;
        _main = main;
        OpenCommand = new RelayCommand(() => Navigator.Go?.Invoke(goal.NavKey));
    }

    public Goal Goal { get; }
    public RelayCommand OpenCommand { get; }

    // El menú se crea después de Home, así que la sección se busca cuando hace falta.
    private NavItem? Nav => _main.NavItems?.FirstOrDefault(n => n.Key == Goal.NavKey);

    public string Glyph => Nav?.Glyph ?? string.Empty;
    public string Title => T($"Goal.{Goal.Key}.Title");

    /// <summary>Nombre de la sección a la que lleva, para que el usuario aprenda dónde está cada cosa.</summary>
    public string Destination => Nav?.Title ?? string.Empty;
}

/// <summary>Pantalla Home: qué está activado y qué no, con interruptor para cada función.</summary>
public sealed class HomeViewModel : LocalizedObject, IActivatable
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };

    private readonly MainViewModel _homeMain;

    /// <summary>Consejos «¿Sabías que…?» y recorrido guiado (viven en el asistente de bienvenida).</summary>
    public OnboardingViewModel Onboarding => _homeMain.Onboarding;

    public HomeViewModel(MainViewModel main)
    {
        _homeMain = main;
        Features = new ObservableCollection<FeatureCard>
        {
            new("Timer", "", "Timer", CostLevel.None,
                () => main.Timer.IsHolding, v => main.Timer.IsHolding = v,
                () => T("Home.Timer.Summary", main.Timer.TargetText)),

            new("GameMode", "", "GameMode", CostLevel.Low,
                () => main.GameMode.Enabled, v => main.GameMode.Enabled = v,
                () => main.GameMode.IsActive ? main.GameMode.StatusTitle : T("Home.GameMode.Summary", main.GameMode.Games.Count)),

            new("Vibrance", "", "Vibrance", CostLevel.None,
                () => main.Vibrance.GlobalEnabled,
                v => main.Vibrance.GlobalEnabled = v,
                () => T("Home.Vibrance.Summary", main.Vibrance.GlobalEnabled ? main.Vibrance.GlobalPercentText : T("Home.Off"), main.Vibrance.Rules.Count),
                inBulk: false),

            new("Overlay", "", "Overlay", CostLevel.Low,
                () => main.Overlay.Enabled, v => main.Overlay.Enabled = v,
                () => T("Home.Overlay.Summary", main.Overlay.HasHotkey ? main.Overlay.SelectedHotkey?.Title ?? string.Empty : T("Ovl.Hotkey.None")),
                inBulk: false),

            new("RamPeriodic","", "Ram", CostLevel.None,
                () => main.Ram.PeriodicEnabled, v => main.Ram.PeriodicEnabled = v,
                () => T("Home.RamPeriodic.Summary", main.Ram.PeriodicMinutes)),

            new("RamSmart", "", "Ram", CostLevel.Low,
                () => main.Ram.SmartEnabled, v => main.Ram.SmartEnabled = v,
                () => T("Home.RamSmart.Summary", main.Ram.StandbyThresholdGb, main.Ram.FreeBelowPercent)),

            new("Rules", "", "Processes", CostLevel.Low,
                () => main.Processes.RulesEnabled, v => main.Processes.RulesEnabled = v,
                () => main.Processes.RuleCount == 0 ? T("Home.Rules.None") : T("Home.Rules.Summary", main.Processes.RuleCount),
                canToggle: () => main.Processes.RuleCount > 0),

            new("Balance", "", "Processes", CostLevel.Medium,
                () => main.Processes.BalanceEnabled, v => main.Processes.BalanceEnabled = v,
                () => T("Home.Balance.Summary", main.Processes.BalanceThreshold, main.Processes.BalanceSeconds)),

            new("Autostart", "", "Settings", CostLevel.None,
                () => main.Settings.StartWithWindows, v => main.Settings.StartWithWindows = v,
                () => T(main.Settings.StartWithWindows ? "Home.Autostart.On" : "Home.Autostart.Off"),
                error: () => main.Settings.AutoStartStatus),

            new("Tray", "", "Settings", CostLevel.None,
                () => main.Settings.CloseToTray, v => main.Settings.CloseToTray = v,
                () => T(main.Settings.CloseToTray ? "Home.Tray.On" : "Home.Tray.Off")),

            new("Tweaks", "", "Tweaks", CostLevel.None,
                () => false, null,
                () => T("Home.Tweaks.Summary", main.Tweaks.ActiveCount, main.Tweaks.Total)),
        };

        // Cuando cualquier pestaña cambia su configuración, Home lo refleja.
        foreach (var source in new INotifyPropertyChanged[] { main.Timer, main.GameMode, main.Ram, main.Processes, main.Settings, main.Tweaks, main.Vibrance })
            source.PropertyChanged += (_, _) => Refresh();

        foreach (var goal in SearchViewModel.Goals.Where(g => g.OnHome))
            Goals.Add(new GoalTile(goal, main));

        EnableAllCommand = new RelayCommand(() => SetAll(true));
        DisableAllCommand = new RelayCommand(() => SetAll(false));
        GoCommand = new RelayCommand<string>(key => { if (key is not null) Navigator.Go?.Invoke(key); });

        _timer.Tick += (_, _) => Refresh();
    }

    /// <summary>Medidores en vivo y nivel de optimización (Home activa el sondeo del panel mientras se ve).</summary>
    public DashboardViewModel Dashboard => _homeMain.Dashboard;

    public string HeroTweaksText => T("Home.Hero.Tweaks", _homeMain.Tweaks.ActiveCount, _homeMain.Tweaks.Total);

    public ObservableCollection<FeatureCard> Features { get; }
    public ObservableCollection<GoalTile> Goals { get; } = new();
    public RelayCommand EnableAllCommand { get; }
    public RelayCommand DisableAllCommand { get; }
    public RelayCommand<string> GoCommand { get; }

    private IEnumerable<FeatureCard> Toggleable => Features.Where(f => f.CanToggle);

    public string SummaryText => T("Home.Summary", Toggleable.Count(f => f.IsOn), Features.Count(f => f.HasToggle));

    private void SetAll(bool enabled)
    {
        foreach (var card in Features.Where(f => f.CanToggle && f.InBulk).ToList())
            card.IsOn = enabled;

        Refresh();
    }

    private void Refresh()
    {
        foreach (var card in Features)
            card.Refresh();

        OnPropertyChanged(nameof(SummaryText));
        OnPropertyChanged(nameof(HeroTweaksText));
    }

    /// <summary>Solo se refresca mientras Home está en pantalla (cada 2 s, por si algo cambia por su cuenta).</summary>
    public void SetActive(bool active)
    {
        if (active)
        {
            Refresh();
            _timer.Start();
        }
        else
        {
            _timer.Stop();
        }
    }
}
