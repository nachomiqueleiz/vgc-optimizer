using System.Collections.ObjectModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using WinForge.Core.Memory;
using WinForge.Core.Platform;

namespace WinForge.ViewModels;

/// <summary>Una recomendación del panel: un tweak recomendado que todavía no está activo.</summary>
public sealed class RecommendationItem : LocalizedObject
{
    public RecommendationItem(TweakItemViewModel tweak)
    {
        Tweak = tweak;
        ApplyCommand = new AsyncRelayCommand(() => Tweak.ApplyAsync(), () => Tweak.IsIdle);

        // El botón se bloquea mientras se aplica y el error (si lo hay) se muestra en la propia tarjeta.
        Tweak.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(TweakItemViewModel.Error))
                OnPropertyChanged(nameof(Error));
            else if (e.PropertyName == nameof(TweakItemViewModel.IsBusy) || e.PropertyName == nameof(TweakItemViewModel.IsIdle))
                ApplyCommand.NotifyCanExecuteChanged();
        };
    }

    public string? Error => Tweak.Error;

    public TweakItemViewModel Tweak { get; }
    public string Name => Tweak.Name;
    public string Description => Tweak.Description;
    public string ImpactLabel => Tweak.ImpactLabel;
    public AsyncRelayCommand ApplyCommand { get; }
}

public sealed class DashboardViewModel : LocalizedObject, IActivatable
{
    /// <summary>"Primeros pasos": botones que llevan a la pestaña indicada en el parámetro.</summary>
    public RelayCommand<string> GoCommand { get; }

    private readonly TweaksViewModel _tweaks;
    private readonly SystemMetrics _metrics = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };

    private double _cpuPercent;
    private double _ramPercent;
    private double _diskPercent;
    private string _ramDetail = string.Empty;
    private string _diskDetail = string.Empty;
    private string _uptime = string.Empty;
    private int _score;
    private bool _hasScanned;
    private DateTime? _lastScan;

    public DashboardViewModel(TweaksViewModel tweaks)
    {
        _tweaks = tweaks;
        _tweaks.StateChanged += OnTweaksStateChanged;

        ScanCommand = new AsyncRelayCommand(ScanAsync, () => !_tweaks.IsScanning);
        _tweaks.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(TweaksViewModel.IsScanning))
            {
                OnPropertyChanged(nameof(IsScanning));
                ScanCommand.NotifyCanExecuteChanged();
            }
            else if (e.PropertyName == nameof(TweaksViewModel.Scanned))
            {
                OnPropertyChanged(nameof(ScanProgressText));
            }
        };

        // El sondeo de 1 s lo arranca MainViewModel (IActivatable) solo cuando esta pestaña está en pantalla.
        _timer.Tick += (_, _) => Sample();
        Sample();

        GoCommand = new RelayCommand<string>(key => { if (key is not null) Navigator.Go?.Invoke(key); });
    }

    public AsyncRelayCommand ScanCommand { get; }

    public ObservableCollection<RecommendationItem> Recommendations { get; } = new();

    public bool IsScanning => _tweaks.IsScanning;
    public string ScanProgressText => $"{T("Dashboard.Scanning")} {_tweaks.Scanned}/{_tweaks.Total}";

    public double CpuPercent { get => _cpuPercent; private set => SetProperty(ref _cpuPercent, value); }
    public double RamPercent { get => _ramPercent; private set => SetProperty(ref _ramPercent, value); }
    public double DiskPercent { get => _diskPercent; private set => SetProperty(ref _diskPercent, value); }
    public string RamDetail { get => _ramDetail; private set => SetProperty(ref _ramDetail, value); }
    public string DiskDetail { get => _diskDetail; private set => SetProperty(ref _diskDetail, value); }
    public string Uptime { get => _uptime; private set => SetProperty(ref _uptime, value); }

    public bool HasScanned
    {
        get => _hasScanned;
        private set => SetProperty(ref _hasScanned, value);
    }

    public int Score
    {
        get => _score;
        private set
        {
            if (SetProperty(ref _score, value))
            {
                OnPropertyChanged(nameof(StatusText));
                OnPropertyChanged(nameof(ScoreText));
            }
        }
    }

    public string ScoreText => HasScanned ? $"{Score}%" : "—";

    public string StatusText => !HasScanned
        ? T("Dashboard.StatusUnknown")
        : Score >= 80 ? T("Dashboard.StatusGood")
        : Score >= 40 ? T("Dashboard.StatusMedium")
        : T("Dashboard.StatusLow");

    public string ActiveTweaksText => $"{_tweaks.ActiveCount} / {_tweaks.Total}";

    public string LastScanText => _lastScan is { } t ? t.ToString("g", System.Globalization.CultureInfo.CurrentUICulture) : T("Dashboard.Never");

    public bool HasRecommendations => Recommendations.Count > 0;

    private async Task ScanAsync()
    {
        await _tweaks.ScanAsync();
        _lastScan = DateTime.Now;
        HasScanned = true;
        Refresh();
    }

    private void OnTweaksStateChanged()
    {
        if (!_tweaks.IsScanning && (HasScanned || _tweaks.AllItems.Any(i => i.IsActive)))
        {
            HasScanned = true;
            _lastScan ??= DateTime.Now;
            Refresh();
        }
    }

    private void Refresh()
    {
        var recommended = _tweaks.AllItems.Where(i => i.Recommended).ToList();
        Score = recommended.Count == 0 ? 100 : (int)Math.Round(recommended.Count(i => i.IsActive) * 100.0 / recommended.Count);

        Recommendations.Clear();
        foreach (var item in recommended.Where(i => !i.IsActive).OrderByDescending(i => i.Impact).Take(8))
            Recommendations.Add(new RecommendationItem(item));

        OnPropertyChanged(nameof(HasRecommendations));
        OnPropertyChanged(nameof(ActiveTweaksText));
        OnPropertyChanged(nameof(LastScanText));
        OnPropertyChanged(nameof(ScoreText));
        OnPropertyChanged(nameof(StatusText));
    }

    private void Sample()
    {
        CpuPercent = _metrics.SampleCpuPercent();

        var memory = MemoryCleaner.GetSnapshot();
        RamPercent = memory.UsedPercent;
        RamDetail = $"{ByteFormat.Format(memory.UsedBytes)} / {ByteFormat.Format(memory.TotalBytes)}";

        var (diskUsed, diskFree, diskTotal) = SystemMetrics.GetSystemDisk();
        DiskPercent = diskUsed;
        DiskDetail = $"{ByteFormat.Format(diskFree)} {T("Dashboard.Free")} / {ByteFormat.Format(diskTotal)}";

        var uptime = SystemMetrics.Uptime;
        Uptime = uptime.TotalDays >= 1
            ? $"{(int)uptime.TotalDays}d {uptime.Hours:00}h {uptime.Minutes:00}m"
            : $"{uptime.Hours:00}h {uptime.Minutes:00}m {uptime.Seconds:00}s";
    }

    /// <summary>Con la ventana oculta se detiene el sondeo de CPU/RAM/disco.</summary>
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

    protected override void OnLanguageChanged()
    {
        base.OnLanguageChanged();
        Sample();
    }
}
