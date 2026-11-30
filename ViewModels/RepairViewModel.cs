using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using WinForge.Core.Common;
using WinForge.Core.Platform;
using WinForge.Core.Repair;
using WinForge.Views;

namespace WinForge.ViewModels;

public sealed class RepairTab : LocalizedObject
{
    public RepairTab(string key, string glyph, RepairGroup? group)
    {
        Key = key;
        Glyph = glyph;
        Group = group;
    }

    public string Key { get; }
    public string Glyph { get; }
    public RepairGroup? Group { get; }
    public string Title => T($"Repair.Tab.{Key}");
}

/// <summary>Una reparación en la lista: nombre, qué hace, cuánto tarda y cómo terminó la última vez que se lanzó.</summary>
public sealed class RepairItem : LocalizedObject
{
    private static readonly Brush GoodBrush = Frozen(0x34, 0xD3, 0x99);
    private static readonly Brush BadBrush = Frozen(0xF8, 0x71, 0x71);
    private static readonly Brush MutedBrush = Frozen(0x9A, 0x9A, 0xA8);

    private static Brush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private readonly RepairViewModel _owner;
    private bool? _lastOk;
    private bool _lastCancelled;
    private DateTime _lastAt;

    public RepairItem(RepairAction action, RepairViewModel owner)
    {
        Action = action;
        _owner = owner;
        RunCommand = new RelayCommand(() => _ = _owner.RunAsync(this), () => _owner.CanStart);
    }

    public RepairAction Action { get; }
    public RelayCommand RunCommand { get; }

    public string Name => T(Action.NameKey);
    public string Description => T(Action.DescriptionKey);
    public bool RequiresReboot => Action.RequiresReboot;

    public string DurationText => T($"Repair.Duration.{Action.Duration}");

    public bool IsRunning => _owner.Current == this;

    /// <summary>Resultado de la última vez que se lanzó en esta sesión (vacío si todavía no se usó).</summary>
    public string LastText => _lastOk switch
    {
        _ when _lastCancelled => T("Repair.Last.Cancelled", _lastAt),
        true => T("Repair.Last.Ok", _lastAt),
        false => T("Repair.Last.Failed", _lastAt),
        null => string.Empty,
    };

    public bool HasLast => _lastOk is not null || _lastCancelled;

    public Brush LastBrush => _lastCancelled ? MutedBrush : _lastOk == true ? GoodBrush : BadBrush;

    public void SetResult(bool ok, bool cancelled)
    {
        _lastOk = ok;
        _lastCancelled = cancelled;
        _lastAt = DateTime.Now;
        OnPropertyChanged(nameof(LastText));
        OnPropertyChanged(nameof(HasLast));
        OnPropertyChanged(nameof(LastBrush));
    }

    public void RefreshState()
    {
        OnPropertyChanged(nameof(IsRunning));
        RunCommand.NotifyCanExecuteChanged();
    }
}

/// <summary>Un síntoma en lenguaje normal («No tengo internet») con las reparaciones que lo suelen resolver, de menos a más drásticas.</summary>
public sealed class RepairSymptom : LocalizedObject
{
    public RepairSymptom(string key, string glyph, IReadOnlyList<RepairItem> items)
    {
        Key = key;
        Glyph = glyph;
        Items = items;
    }

    public string Key { get; }
    public string Glyph { get; }
    public IReadOnlyList<RepairItem> Items { get; }
    public string Title => T($"Repair.Symptom.{Key}");
    public string Hint => T($"Repair.Symptom.{Key}.Hint");
}

/// <summary>
/// Vista «Reparar»: arreglos de un clic para los problemas típicos de Windows (archivos dañados, red, actualizaciones, Store,
/// sonido, impresoras, iconos…). Todas usan las herramientas oficiales de Windows y muestran su salida y su avance en vivo.
/// </summary>
public sealed class RepairViewModel : LocalizedObject
{
    private static readonly Brush GoodBrush = new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99));
    private static readonly Brush BadBrush = new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71));
    private static readonly Brush MutedBrush = new SolidColorBrush(Color.FromRgb(0x9A, 0x9A, 0xA8));

    private readonly Action _restartAsAdmin;
    private readonly Dictionary<string, RepairItem> _byId = new();
    private CancellationTokenSource? _cts;
    private RepairTab _selectedTab;
    private RepairItem? _current;
    private string _stepText = string.Empty;
    private string _lastLine = string.Empty;
    private double _percent;
    private bool _indeterminate = true;
    private bool _hasResult;
    private string _resultTitle = string.Empty;
    private string _resultDetail = string.Empty;
    private Brush _resultBrush = MutedBrush;
    private bool _needsReboot;
    private bool _showLog;
    private string _log = string.Empty;
    private bool _isCancelling;

    public RepairViewModel(Action restartAsAdmin)
    {
        _restartAsAdmin = restartAsAdmin;
        GoodBrush.Freeze();
        BadBrush.Freeze();
        MutedBrush.Freeze();

        foreach (var action in RepairCatalog.All)
        {
            var item = new RepairItem(action, this);
            _byId[action.Id] = item;
            Items.Add(item);
        }

        Symptoms = new[]
        {
            Symptom("NoInternet", "", "FlushDns", "AdapterRestart", "RenewIp", "NetFull"),
            Symptom("WindowsBroken", "", "Sfc", "DismRestore", "Chkdsk"),
            Symptom("UpdateFails", "", "TimeSync", "WuReset", "DismRestore"),
            Symptom("StoreBroken", "", "StoreReset", "StoreReregister", "WuReset"),
            Symptom("NoSound", "", "AudioRestart", "BluetoothRestart"),
            Symptom("Printer", "", "SpoolerClear"),
            Symptom("UiGlitch", "", "RestartExplorer", "IconCache", "FontCache", "SearchRebuild"),
            Symptom("Slow", "", "DiskOptimize", "PerfCounters", "WmiRepair", "ComponentCleanup"),
        };

        Tabs = new ObservableCollection<RepairTab>
        {
            new("Symptoms", "", null),
            new("Integrity", "", RepairGroup.Integrity),
            new("Disk", "", RepairGroup.Disk),
            new("Interface", "", RepairGroup.Interface),
            new("Network", "", RepairGroup.Network),
            new("Updates", "", RepairGroup.Updates),
            new("Devices", "", RepairGroup.Devices),
        };
        _selectedTab = Tabs[0];

        CancelCommand = new RelayCommand(Cancel, () => IsBusy && !_isCancelling);
        RebootCommand = new RelayCommand(Reboot);
        DismissCommand = new RelayCommand(Dismiss);
        ToggleLogCommand = new RelayCommand(() => ShowLog = !ShowLog);
        RestartAsAdminCommand = new RelayCommand(() => _restartAsAdmin());
    }

    private RepairSymptom Symptom(string key, string glyph, params string[] ids) =>
        new(key, glyph, ids.Select(id => _byId[id]).ToList());

    public ObservableCollection<RepairItem> Items { get; } = new();
    public ObservableCollection<RepairTab> Tabs { get; }
    public IReadOnlyList<RepairSymptom> Symptoms { get; }

    public RelayCommand CancelCommand { get; }
    public RelayCommand RebootCommand { get; }
    public RelayCommand DismissCommand { get; }
    public RelayCommand ToggleLogCommand { get; }
    public RelayCommand RestartAsAdminCommand { get; }

    public RepairTab SelectedTab
    {
        get => _selectedTab;
        set
        {
            // El ListBox manda null al refrescar: se ignora.
            if (value is not null && SetProperty(ref _selectedTab, value))
            {
                OnPropertyChanged(nameof(ShowSymptoms));
                OnPropertyChanged(nameof(ShowGroup));
                OnPropertyChanged(nameof(GroupItems));
            }
        }
    }

    public bool ShowSymptoms => _selectedTab.Group is null;
    public bool ShowGroup => !ShowSymptoms;

    public IEnumerable<RepairItem> GroupItems => Items.Where(i => i.Action.Group == _selectedTab.Group);

    public bool IsElevated => SystemMetrics.IsElevated;
    public bool NeedsAdmin => !IsElevated;

    public RepairItem? Current => _current;
    public bool IsBusy => _current is not null;
    public bool CanStart => _current is null && IsElevated;

    public string CurrentName => _current?.Name ?? string.Empty;
    public string StepText { get => _stepText; private set => SetProperty(ref _stepText, value); }
    public string LastLine { get => _lastLine; private set => SetProperty(ref _lastLine, value); }
    public double Percent { get => _percent; private set => SetProperty(ref _percent, value); }
    public bool IsIndeterminate { get => _indeterminate; private set => SetProperty(ref _indeterminate, value); }
    public string PercentText => _indeterminate ? string.Empty : $"{_percent:0}%";

    public bool HasResult { get => _hasResult; private set => SetProperty(ref _hasResult, value); }
    public string ResultTitle { get => _resultTitle; private set => SetProperty(ref _resultTitle, value); }
    public string ResultDetail { get => _resultDetail; private set => SetProperty(ref _resultDetail, value); }
    public Brush ResultBrush { get => _resultBrush; private set => SetProperty(ref _resultBrush, value); }
    public bool NeedsReboot { get => _needsReboot; private set => SetProperty(ref _needsReboot, value); }

    public bool ShowLog
    {
        get => _showLog;
        private set
        {
            if (SetProperty(ref _showLog, value))
                OnPropertyChanged(nameof(LogToggleText));
        }
    }

    public string LogToggleText => T(_showLog ? "Repair.HideLog" : "Repair.ShowLog");
    public string Log { get => _log; private set => SetProperty(ref _log, value); }
    public bool HasLog => _log.Length > 0;

    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(1) };
    private DateTime _startedAt;

    /// <summary>Tiempo que lleva la reparación: demuestra que sigue viva aunque la herramienta no dé avance.</summary>
    public string ElapsedText => T("Repair.Elapsed", (DateTime.Now - _startedAt).ToString(@"m\:ss"));

    /// <summary>sfc escribe todo de golpe al terminar: pasados unos segundos sin una sola línea se explica por qué la barra no se mueve.</summary>
    public bool ShowNoLiveHint => IsBusy && _indeterminate && _lastLine.Length == 0 && (DateTime.Now - _startedAt).TotalSeconds > 8;

    private void OnClockTick(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(ElapsedText));
        OnPropertyChanged(nameof(ShowNoLiveHint));
    }

    private void SetCurrent(RepairItem? item)
    {
        if (item is not null)
        {
            _startedAt = DateTime.Now;
            _clock.Tick -= OnClockTick;
            _clock.Tick += OnClockTick;
            _clock.Start();
        }
        else
        {
            _clock.Stop();
        }

        _current = item;
        _isCancelling = false;
        OnPropertyChanged(nameof(Current));
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(CanStart));
        OnPropertyChanged(nameof(CurrentName));
        foreach (var i in Items)
            i.RefreshState();

        CancelCommand.NotifyCanExecuteChanged();
    }

    public async Task RunAsync(RepairItem item)
    {
        if (!CanStart)
            return;

        if (item.Action.Confirm)
        {
            var answer = Dialogs.Show(T(item.Action.ConfirmKey), item.Name, MessageBoxButton.YesNo, MessageBoxImage.Warning,
                new Dictionary<MessageBoxResult, string> { [MessageBoxResult.Yes] = T("Repair.Confirm.Yes"), [MessageBoxResult.No] = T("Common.Cancel") });
            if (answer != MessageBoxResult.Yes)
                return;
        }

        HasResult = false;
        NeedsReboot = false;
        Log = string.Empty;
        OnPropertyChanged(nameof(HasLog));
        LastLine = string.Empty;
        StepText = T("Repair.Starting");
        Percent = 0;
        IsIndeterminate = true;
        OnPropertyChanged(nameof(PercentText));

        _cts = new CancellationTokenSource();
        SetCurrent(item);
        ChangeLog.Info(T("Log.RepairStart", item.Name));

        // El avance llega desde hilos de trabajo: Progress<T> lo reenvía al hilo de la interfaz.
        var progress = new Progress<RepairProgress>(OnProgress);
        RepairOutcome outcome;
        try
        {
            outcome = await Task.Run(() => RepairService.RunAsync(item.Action, progress, _cts.Token));
        }
        catch (Exception ex)
        {
            outcome = new RepairOutcome(false, false, -1, string.Empty, ex.Message);
        }

        _cts.Dispose();
        _cts = null;
        SetCurrent(null);
        ShowOutcome(item, outcome);
    }

    private readonly System.Text.StringBuilder _liveLog = new();

    private void OnProgress(RepairProgress p)
    {
        StepText = p.StepCount > 1 ? T("Repair.StepOf", p.Step, p.StepCount, T(p.LabelKey)) : T(p.LabelKey);
        // Un «0 %» no dice nada (sfc y DISM se quedan ahí un buen rato): hasta que haya avance real la barra va indeterminada.
        if (p.Fraction is { } fraction && fraction > 0)
        {
            IsIndeterminate = false;
            Percent = Math.Clamp(fraction * 100, 0, 100);
        }

        OnPropertyChanged(nameof(PercentText));

        if (p.Line is not null)
        {
            LastLine = p.Line;
            if (!p.IsProgressLine)
            {
                _liveLog.AppendLine(p.Line);
                Log = _liveLog.ToString();
                OnPropertyChanged(nameof(HasLog));
            }
        }
    }

    private void ShowOutcome(RepairItem item, RepairOutcome outcome)
    {
        _liveLog.Clear();
        Log = outcome.Output;
        OnPropertyChanged(nameof(HasLog));
        item.SetResult(outcome.Success, outcome.Cancelled);

        if (outcome.Cancelled)
        {
            ResultBrush = MutedBrush;
            ResultTitle = T("Repair.Result.Cancelled", item.Name);
            ResultDetail = T("Repair.Result.CancelledDetail");
            ChangeLog.Warning(T("Log.RepairCancelled", item.Name));
        }
        else if (outcome.Success)
        {
            ResultBrush = GoodBrush;
            ResultTitle = T("Repair.Result.Ok", item.Name);
            ResultDetail = SummaryOf(outcome.Output);
            NeedsReboot = item.RequiresReboot;
            ChangeLog.Info(T("Log.RepairDone", item.Name));
            if (item.Action.Id == "FirewallReset")
                ResultDetail = T("Repair.Result.FirewallBackup", RepairCatalog.FirewallBackupPath);
        }
        else
        {
            ResultBrush = BadBrush;
            ResultTitle = T("Repair.Result.Failed", item.Name);
            var reason = outcome.Failure ?? T("Repair.Result.ExitCode", outcome.ExitCode);
            ResultDetail = SummaryOf(outcome.Output) is { Length: > 0 } tail ? $"{reason}\n{tail}" : reason;
            ChangeLog.Error(T("Log.RepairFailed", item.Name, reason));
        }

        HasResult = true;
        ShowLog = false;
    }

    /// <summary>Las últimas líneas con contenido de la herramienta: es lo que Windows dice que pasó (en el idioma del sistema).</summary>
    private static string SummaryOf(string output)
    {
        if (string.IsNullOrWhiteSpace(output))
            return string.Empty;

        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().ToArray();
        return string.Join("\n", lines.Skip(Math.Max(0, lines.Length - 3)));
    }

    private void Cancel()
    {
        if (_cts is null || _isCancelling)
            return;

        _isCancelling = true;
        StepText = T("Repair.Cancelling");
        CancelCommand.NotifyCanExecuteChanged();
        _cts.Cancel();
    }

    private void Dismiss()
    {
        HasResult = false;
        NeedsReboot = false;
    }

    private void Reboot()
    {
        var answer = Dialogs.Show(T("Repair.Reboot.Confirm"), T("Repair.Reboot.Title"), MessageBoxButton.YesNo, MessageBoxImage.Question,
            new Dictionary<MessageBoxResult, string> { [MessageBoxResult.Yes] = T("Repair.Reboot.Yes"), [MessageBoxResult.No] = T("Common.Cancel") });
        if (answer != MessageBoxResult.Yes)
            return;

        // 30 s de margen para guardar el trabajo; «shutdown /a» lo cancela.
        ProcessRunner.Run(ProcessRunner.System32("shutdown.exe"), new[] { "/r", "/t", "30", "/c", T("Repair.Reboot.Reason") });
    }
}
