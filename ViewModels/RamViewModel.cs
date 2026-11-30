using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using WinForge.Core.Memory;
using WinForge.Services;

namespace WinForge.ViewModels;

/// <summary>Vista "Motor RAM": medidor en vivo, limpieza manual y automatización (periódica / por umbral).</summary>
public sealed class RamViewModel : LocalizedObject, IActivatable
{
    private const int HistoryLength = 60;

    private readonly RamAutomationService _ram;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _applyDebounce = new() { Interval = TimeSpan.FromMilliseconds(600) };
    private readonly Queue<double> _usedHistory = new();
    private readonly Queue<double> _standbyHistory = new();

    private RamSettings _settings;
    private bool _loading;
    private MemorySnapshot _snapshot;
    private bool _isCleaning;
    private CleanResult? _lastResult;
    private string _statusText = string.Empty;
    private IReadOnlyList<double> _usedSeries = Array.Empty<double>();
    private IReadOnlyList<double> _standbySeries = Array.Empty<double>();

    public RamViewModel(RamAutomationService ram)
    {
        _ram = ram;
        _settings = SettingsService.Current.Ram;

        CleanNowCommand = new AsyncRelayCommand(CleanNowAsync, () => !IsCleaning);

        _ram.Cleaned += result => Application.Current.Dispatcher.InvokeAsync(() =>
        {
            _lastResult = result;
            RenderStatus();
        });

        // El sondeo de 1 s lo arranca MainViewModel (IActivatable) solo cuando esta pestaña está en pantalla.
        _timer.Tick += (_, _) => Sample();

        _applyDebounce.Tick += (_, _) =>
        {
            _applyDebounce.Stop();
            SettingsService.Current.Ram = _settings;
            SettingsService.Save();
            _ram.Apply(_settings);
        };

        Sample();
    }

    public AsyncRelayCommand CleanNowCommand { get; }

    // ------------------------------------------------------------ medidor

    public MemorySnapshot Snapshot
    {
        get => _snapshot;
        private set => SetProperty(ref _snapshot, value);
    }

    public IReadOnlyList<double> UsedSeries { get => _usedSeries; private set => SetProperty(ref _usedSeries, value); }
    public IReadOnlyList<double> StandbySeries { get => _standbySeries; private set => SetProperty(ref _standbySeries, value); }

    // Anchos relativos de la barra apilada (valores "star" de las columnas del Grid).
    public GridLength UsedWidth => new(Math.Max(0, _snapshot.UsedPercent), GridUnitType.Star);
    public GridLength StandbyWidth => new(Math.Max(0, _snapshot.StandbyPercent), GridUnitType.Star);
    public GridLength FreeWidth => new(Math.Max(0, 100 - _snapshot.UsedPercent - _snapshot.StandbyPercent), GridUnitType.Star);

    public string TotalText => ByteFormat.Format(_snapshot.TotalBytes);
    public string UsedText => $"{ByteFormat.Format(_snapshot.UsedBytes)} ({_snapshot.UsedPercent:0}%)";
    public string StandbyText => $"{ByteFormat.Format(_snapshot.StandbyBytes)} ({_snapshot.StandbyPercent:0}%)";
    public string ModifiedText => ByteFormat.Format(_snapshot.ModifiedBytes);
    public string FreeText => $"{ByteFormat.Format(_snapshot.FreeBytes)} ({_snapshot.FreePercent:0}%)";

    public bool StandbyUnavailable => !_snapshot.StandbyKnown;

    // ------------------------------------------------------ limpieza manual

    public bool IsCleaning
    {
        get => _isCleaning;
        private set
        {
            if (SetProperty(ref _isCleaning, value))
                CleanNowCommand.NotifyCanExecuteChanged();
        }
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    private async Task CleanNowAsync()
    {
        var targets = (CleanTargets)_settings.Targets;
        if (targets == CleanTargets.None)
            targets = CleanTargets.Standard;

        IsCleaning = true;
        StatusText = T("Ram.Cleaning");

        try
        {
            await _ram.Cleaner.CleanAsync(targets, CleanTrigger.Manual);
        }
        catch (Exception ex)
        {
            StatusText = ex.Message;
        }
        finally
        {
            IsCleaning = false;
            Sample();
        }
    }

    /// <summary>Con la ventana oculta se detiene el sondeo del medidor (la limpieza automática sigue funcionando).</summary>
    public void SetActive(bool active)
    {
        if (active)
        {
            Sample();
            _timer.Start();
        }
        else
        {
            _timer.Stop();
        }
    }

    private void RenderStatus()
    {
        if (_lastResult is null)
            return;

        var failed = _lastResult.Steps.Where(s => !s.Success).ToList();
        var text = T("Ram.CleanedFmt", ByteFormat.Format(_lastResult.FreedBytes), (long)_lastResult.Duration.TotalMilliseconds);

        if (failed.Count > 0)
            text += $"  ⚠ {T("Ram.PartialFailure")} ({string.Join(", ", failed.Select(f => $"{T("Ram.Target." + f.Target)} {f.ErrorCodeHex}"))})";

        StatusText = text;
    }

    // ----------------------------------------------------------- muestreo

    private void Sample()
    {
        var snapshot = MemoryCleaner.GetSnapshot();
        Snapshot = snapshot;

        Push(_usedHistory, snapshot.UsedPercent);
        Push(_standbyHistory, snapshot.UsedPercent + snapshot.StandbyPercent);
        UsedSeries = _usedHistory.ToArray();
        StandbySeries = _standbyHistory.ToArray();

        OnPropertyChanged(nameof(UsedWidth));
        OnPropertyChanged(nameof(StandbyWidth));
        OnPropertyChanged(nameof(FreeWidth));
        OnPropertyChanged(nameof(TotalText));
        OnPropertyChanged(nameof(UsedText));
        OnPropertyChanged(nameof(StandbyText));
        OnPropertyChanged(nameof(ModifiedText));
        OnPropertyChanged(nameof(FreeText));
        OnPropertyChanged(nameof(StandbyUnavailable));
    }

    private static void Push(Queue<double> queue, double value)
    {
        queue.Enqueue(value);
        while (queue.Count > HistoryLength)
            queue.Dequeue();
    }

    // ------------------------------------------------- configuración (UI)

    public bool TargetWorkingSets { get => HasTarget(CleanTargets.WorkingSets); set => SetTarget(CleanTargets.WorkingSets, value); }
    public bool TargetModifiedPages { get => HasTarget(CleanTargets.ModifiedPages); set => SetTarget(CleanTargets.ModifiedPages, value); }
    public bool TargetStandbyList { get => HasTarget(CleanTargets.StandbyList); set => SetTarget(CleanTargets.StandbyList, value); }
    public bool TargetSystemFileCache { get => HasTarget(CleanTargets.SystemFileCache); set => SetTarget(CleanTargets.SystemFileCache, value); }

    public bool PeriodicEnabled
    {
        get => _settings.PeriodicEnabled;
        set => Change(_settings.PeriodicEnabled, value, v => _settings.PeriodicEnabled = v);
    }

    public double PeriodicMinutes
    {
        get => _settings.PeriodicMinutes;
        set => Change(_settings.PeriodicMinutes, (int)Math.Round(value), v => _settings.PeriodicMinutes = v);
    }

    public bool SmartEnabled
    {
        get => _settings.SmartEnabled;
        set => Change(_settings.SmartEnabled, value, v => _settings.SmartEnabled = v);
    }

    public double StandbyThresholdGb
    {
        get => _settings.StandbyThresholdGb;
        set => Change(_settings.StandbyThresholdGb, (int)Math.Round(value), v => _settings.StandbyThresholdGb = v);
    }

    public double FreeBelowPercent
    {
        get => _settings.FreeBelowPercent;
        set => Change(_settings.FreeBelowPercent, (int)Math.Round(value), v => _settings.FreeBelowPercent = v);
    }

    public double CooldownSeconds
    {
        get => _settings.CooldownSeconds;
        set => Change(_settings.CooldownSeconds, (int)Math.Round(value), v => _settings.CooldownSeconds = v);
    }

    public bool SkipForeground
    {
        get => _settings.SkipForeground;
        set => Change(_settings.SkipForeground, value, v => _settings.SkipForeground = v);
    }

    public string ExcludedProcesses
    {
        get => _settings.ExcludedProcesses;
        set => Change(_settings.ExcludedProcesses, value ?? string.Empty, v => _settings.ExcludedProcesses = v);
    }

    /// <summary>Recarga los controles desde la configuración persistida (tras aplicar un perfil con ajustes de RAM).</summary>
    public void ReloadFromSettings()
    {
        _loading = true;
        _settings = SettingsService.Current.Ram;
        OnPropertyChanged(string.Empty);
        _loading = false;
    }

    private bool HasTarget(CleanTargets flag) => ((CleanTargets)_settings.Targets).HasFlag(flag);

    private void SetTarget(CleanTargets flag, bool enabled)
    {
        var targets = (CleanTargets)_settings.Targets;
        var updated = enabled ? targets | flag : targets & ~flag;
        if (updated == targets)
            return;

        _settings.Targets = (int)updated;
        OnPropertyChanged(string.Empty);
        ScheduleApply();
    }

    private void Change<TValue>(TValue current, TValue value, Action<TValue> assign)
    {
        if (_loading || EqualityComparer<TValue>.Default.Equals(current, value))
            return;

        assign(value);
        OnPropertyChanged(string.Empty);
        ScheduleApply();
    }

    private void ScheduleApply()
    {
        // Debounce: al arrastrar un slider no se reinician los bucles en cada valor intermedio.
        _applyDebounce.Stop();
        _applyDebounce.Start();
    }

    protected override void OnLanguageChanged()
    {
        base.OnLanguageChanged();
        RenderStatus();
    }
}
