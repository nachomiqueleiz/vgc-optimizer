using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using WinForge.Core.Check;
using WinForge.Core.Common;
using WinForge.Core.Diagnostics;
using WinForge.Views;

namespace WinForge.ViewModels;

public sealed class TestTab : LocalizedObject
{
    public TestTab(string key, string glyph)
    {
        Key = key;
        Glyph = glyph;
    }

    public string Key { get; }
    public string Glyph { get; }
    public string Title => T($"Tests.Tab.{Key}");
}

/// <summary>Una línea de resultado con su estado (bien, aviso o mal).</summary>
public sealed class TestLine
{
    public TestLine(string glyph, string text, Brush brush)
    {
        Glyph = glyph;
        Text = text;
        Brush = brush;
    }

    public string Glyph { get; }
    public string Text { get; }
    public Brush Brush { get; }
}

/// <summary>
/// Pantalla «Pruebas»: salud del sistema (latencia DPC), ratón, teclado, monitor, mando, disco y reflejos. Todo se mide de verdad en tu equipo;
/// ninguna prueba cambia ajustes de Windows.
/// </summary>
public sealed class TestsViewModel : LocalizedObject, IActivatable
{
    private static readonly Brush Good = Frozen(0x34, 0xD3, 0x99);
    private static readonly Brush Warn = Frozen(0xF5, 0xA5, 0x24);
    private static readonly Brush Bad = Frozen(0xF8, 0x71, 0x71);
    private static readonly Brush Muted = Frozen(0x9A, 0x9A, 0xA8);

    private static Brush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private static (string Glyph, Brush Brush) Mark(HealthLevel level) => level switch
    {
        HealthLevel.Good => ("", Good),
        HealthLevel.Warning => ("", Warn),
        _ => ("", Bad),
    };

    private readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromMilliseconds(16) };
    private TestTab _selected;
    private bool _active;
    private CancellationTokenSource? _cts;

    public TestsViewModel()
    {
        Tabs = new ObservableCollection<TestTab>
        {
            new("Health", ""), new("Mouse", ""), new("Keyboard", ""), new("Monitor", ""),
            new("Gamepad", ""), new("Disk", ""), new("Memory", "\uE950"), new("Reflex", ""),
        };
        _selected = Tabs[0];

        RunHealthCommand = new AsyncRelayCommand(RunHealthAsync, () => !HealthBusy);
        ResetMouseCommand = new RelayCommand(() => { Mouse?.Reset(); MouseText = T("Tests.Mouse.Waiting"); MousePeakText = string.Empty; });
        ResetKeysCommand = new RelayCommand(() => { _pressed.Clear(); _maxKeys = 0; RefreshKeys(); });
        DeadPixelsCommand = new RelayCommand(() => new ScreenTestWindow().Show());
        MeasureHzCommand = new AsyncRelayCommand(MeasureGamepadHzAsync, () => !PadBusy && PadConnected);
        MeasureDriftCommand = new AsyncRelayCommand(MeasureDriftAsync, () => !PadBusy && PadConnected);
        RunDiskCommand = new AsyncRelayCommand(RunDiskAsync, () => !DiskBusy);
        LaunchMemoryCommand = new RelayCommand(LaunchMemory);
        RefreshMemoryCommand = new AsyncRelayCommand(RefreshMemoryAsync, () => !MemoryBusy);
        ReflexClickCommand = new RelayCommand(ReflexClick);
        RefreshMonitorCommand = new RelayCommand(RefreshMonitor);

        foreach (var drive in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady))
            Drives.Add(drive.Name);

        SelectedDrive = Drives.FirstOrDefault(d => d.StartsWith(Path.GetPathRoot(Environment.SystemDirectory) ?? "C:", StringComparison.OrdinalIgnoreCase)) ?? Drives.FirstOrDefault();

        _tick.Tick += (_, _) => OnTick();
        _reflexTimer.Tick += (_, _) =>
        {
            _reflexTimer.Stop();
            ReflexState = "Go";
            _reflexWatch.Restart();
        };

        RefreshMonitor();
        MouseText = T("Tests.Mouse.Waiting");
    }

    public ObservableCollection<TestTab> Tabs { get; }

    public TestTab SelectedTab
    {
        get => _selected;
        set
        {
            if (value is null || !SetProperty(ref _selected, value))
                return;

            OnPropertyChanged(nameof(ShowHealth));
            OnPropertyChanged(nameof(ShowMouse));
            OnPropertyChanged(nameof(ShowKeyboard));
            OnPropertyChanged(nameof(ShowMonitor));
            OnPropertyChanged(nameof(ShowGamepad));
            OnPropertyChanged(nameof(ShowDisk));
            OnPropertyChanged(nameof(ShowMemory));
            OnPropertyChanged(nameof(ShowReflex));
            SyncMouse();
            if (ShowMonitor)
                RefreshMonitor();

            if (ShowMemory && !_memoryLoaded)
                _ = RefreshMemoryAsync();
        }
    }

    public bool ShowHealth => _selected.Key == "Health";
    public bool ShowMouse => _selected.Key == "Mouse";
    public bool ShowKeyboard => _selected.Key == "Keyboard";
    public bool ShowMonitor => _selected.Key == "Monitor";
    public bool ShowGamepad => _selected.Key == "Gamepad";
    public bool ShowDisk => _selected.Key == "Disk";
    public bool ShowMemory => _selected.Key == "Memory";
    public bool ShowReflex => _selected.Key == "Reflex";

    /// <summary>La pantalla solo trabaja (sondeo del mando, ratón en bruto) mientras está a la vista.</summary>
    public void SetActive(bool active)
    {
        _active = active;
        if (active)
            _tick.Start();
        else
            _tick.Stop();

        SyncMouse();
    }

    private void OnTick()
    {
        if (ShowGamepad)
            UpdatePad();

        if (ShowMouse)
            UpdateMouse();
    }

    // ------------------------------------------------------------------ salud (DPC)

    private bool _healthBusy;
    private double _healthProgress;
    private string _healthStatus = string.Empty;

    public AsyncRelayCommand RunHealthCommand { get; }
    public ObservableCollection<TestLine> HealthLines { get; } = new();
    public bool HealthBusy { get => _healthBusy; private set { if (SetProperty(ref _healthBusy, value)) RunHealthCommand.NotifyCanExecuteChanged(); } }
    public double HealthProgress { get => _healthProgress; private set => SetProperty(ref _healthProgress, value); }
    public string HealthStatus { get => _healthStatus; private set => SetProperty(ref _healthStatus, value); }

    private async Task RunHealthAsync()
    {
        HealthBusy = true;
        HealthProgress = 0;
        HealthLines.Clear();
        HealthStatus = T("Tests.Health.Running");
        try
        {
            var progress = new Progress<double>(p => HealthProgress = p);
            var result = await SystemHealth.RunAsync(10, progress, CancellationToken.None);

            var (lg, lb) = Mark(result.Latency);
            HealthLines.Add(new TestLine(lg, T("Tests.Health.Latency", result.MaxStallMicros.ToString("0"), result.Stalls), lb));

            var dpcLevel = result.AvgDpcPercent > 5 ? HealthLevel.Bad : result.AvgDpcPercent > 2.5 || result.MaxDpcPercent > 20 ? HealthLevel.Warning : HealthLevel.Good;
            var (dg, db) = Mark(dpcLevel);
            HealthLines.Add(new TestLine(dg, T("Tests.Health.Dpc", result.AvgDpcPercent.ToString("0.0"), result.MaxDpcPercent.ToString("0.0"), result.AvgDpcRate.ToString("0")), db));

            var intLevel = result.AvgInterruptPercent > 5 ? HealthLevel.Bad : result.AvgInterruptPercent > 2 ? HealthLevel.Warning : HealthLevel.Good;
            var (ig, ib) = Mark(intLevel);
            HealthLines.Add(new TestLine(ig, T("Tests.Health.Interrupts", result.AvgInterruptPercent.ToString("0.0"), result.MaxInterruptPercent.ToString("0.0")), ib));

            var (rg, rb) = Mark(result.Drivers);
            HealthLines.Add(new TestLine(rg, T("Tests.Health.Drivers", result.ProblemDevices, result.OldDrivers), rb));

            HealthStatus = result.Latency == HealthLevel.Good && result.Drivers == HealthLevel.Good
                ? T("Tests.Health.AllGood")
                : T("Tests.Health.Advice");
            ChangeLog.Info(T("Log.HealthTest", result.MaxStallMicros.ToString("0"), result.AvgDpcPercent.ToString("0.0")));
        }
        catch (Exception ex)
        {
            HealthStatus = T("Tests.Failed", ex.Message);
        }
        finally
        {
            HealthBusy = false;
        }
    }

    // ------------------------------------------------------------------ ratón

    private string _mouseText = string.Empty;
    private string _mousePeak = string.Empty;
    private string _cpsText = string.Empty;
    private readonly List<long> _clicks = new();
    private int _fakeDoubles;

    public RawMouse? Mouse { get; set; }
    public RelayCommand ResetMouseCommand { get; }
    public string MouseText { get => _mouseText; private set => SetProperty(ref _mouseText, value); }
    public string MousePeakText { get => _mousePeak; private set => SetProperty(ref _mousePeak, value); }
    public string CpsText { get => _cpsText; private set => SetProperty(ref _cpsText, value); }

    public void SyncMouse()
    {
        if (Mouse is null)
            return;

        if (_active && ShowMouse)
            Mouse.Start();
        else
            Mouse.Stop();
    }

    private void UpdateMouse()
    {
        if (Mouse?.Snapshot() is { } snapshot)
        {
            MouseText = T("Tests.Mouse.Hz", snapshot.Average.ToString("0"));
            MousePeakText = T("Tests.Mouse.Peak", snapshot.Peak.ToString("0"), snapshot.Samples);
        }
    }

    /// <summary>Clic en la zona de prueba: cuenta clics por segundo y detecta «dobles clics» imposibles (menos de 40 ms entre dos clics).</summary>
    public void RegisterClick()
    {
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        var ms = _clicks.Count == 0 ? double.MaxValue : (now - _clicks[^1]) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        if (_clicks.Count == 0 || ms > 3000)
        {
            _clicks.Clear();
            _fakeDoubles = 0;
        }
        else if (ms < 40)
        {
            _fakeDoubles++;
        }

        _clicks.Add(now);
        var span = (now - _clicks[0]) / (double)System.Diagnostics.Stopwatch.Frequency;
        var cps = span > 0.2 ? (_clicks.Count - 1) / span : 0;
        CpsText = T("Tests.Mouse.Cps", _clicks.Count, cps.ToString("0.0"), _fakeDoubles);
    }

    // ------------------------------------------------------------------ teclado

    private readonly HashSet<string> _pressed = new();
    private int _maxKeys;

    public RelayCommand ResetKeysCommand { get; }
    public string KeysText => _pressed.Count == 0 ? T("Tests.Keys.None") : string.Join("  ", _pressed.OrderBy(k => k));
    public string KeysCountText => T("Tests.Keys.Count", _pressed.Count, _maxKeys);

    public void KeyDown(string key)
    {
        if (_pressed.Add(key))
        {
            _maxKeys = Math.Max(_maxKeys, _pressed.Count);
            RefreshKeys();
        }
    }

    public void KeyUp(string key)
    {
        if (_pressed.Remove(key))
            RefreshKeys();
    }

    private void RefreshKeys()
    {
        OnPropertyChanged(nameof(KeysText));
        OnPropertyChanged(nameof(KeysCountText));
    }

    // ------------------------------------------------------------------ monitor

    private string _monitorText = string.Empty;

    public RelayCommand DeadPixelsCommand { get; }
    public RelayCommand RefreshMonitorCommand { get; }
    public string MonitorText { get => _monitorText; private set => SetProperty(ref _monitorText, value); }

    private void RefreshMonitor()
    {
        var info = DisplayModes.Read();
        var hz = DisplayModes.CompositorHz();
        var adapter = DisplayModes.PrimaryAdapterName() ?? "—";
        MonitorText = info is null
            ? T("Tests.Monitor.Unknown")
            : T("Tests.Monitor.Info", $"{info.Width}×{info.Height}", info.CurrentHz, info.MaxHz, hz is { } real ? real.ToString("0.00") : "—", adapter);
    }

    // ------------------------------------------------------------------ mando

    private PadState _pad = new(false, 0, 0, 0, 0, 0, 0, 0, 0);
    private int _slot = -1;
    private bool _padBusy;
    private string _padResult = string.Empty;

    public AsyncRelayCommand MeasureHzCommand { get; }
    public AsyncRelayCommand MeasureDriftCommand { get; }
    public bool PadConnected => _pad.Connected;
    public bool PadBusy { get => _padBusy; private set { if (SetProperty(ref _padBusy, value)) { MeasureHzCommand.NotifyCanExecuteChanged(); MeasureDriftCommand.NotifyCanExecuteChanged(); } } }
    public string PadResult { get => _padResult; private set => SetProperty(ref _padResult, value); }
    public string PadStatus => _pad.Connected ? T("Tests.Pad.Connected", _slot + 1) : T("Tests.Pad.None");
    public string PadButtons => _pad.Connected ? string.Join("  ", XInputPad.ButtonNames.Where(b => (_pad.Buttons & b.Mask) != 0).Select(b => b.Name)) : string.Empty;
    public string PadSticks => _pad.Connected
        ? T("Tests.Pad.Sticks", _pad.LeftX.ToString("0.00"), _pad.LeftY.ToString("0.00"), _pad.RightX.ToString("0.00"), _pad.RightY.ToString("0.00"),
            (_pad.LeftTrigger * 100).ToString("0"), (_pad.RightTrigger * 100).ToString("0"))
        : string.Empty;

    // Posición de los sticks para dibujarlos (−1 a 1 → 0 a 1).
    public double LeftStickX => (_pad.LeftX + 1) / 2;
    public double LeftStickY => (1 - _pad.LeftY) / 2;
    public double RightStickX => (_pad.RightX + 1) / 2;
    public double RightStickY => (1 - _pad.RightY) / 2;

    private void UpdatePad()
    {
        if (PadBusy && _slot >= 0)
            return;

        if (_slot < 0 || !XInputPad.Read(_slot).Connected)
            _slot = XInputPad.FirstConnected();

        _pad = _slot >= 0 ? XInputPad.Read(_slot) : new PadState(false, 0, 0, 0, 0, 0, 0, 0, 0);
        OnPropertyChanged(string.Empty);
        MeasureHzCommand.NotifyCanExecuteChanged();
        MeasureDriftCommand.NotifyCanExecuteChanged();
    }

    private async Task MeasureGamepadHzAsync()
    {
        PadBusy = true;
        PadResult = T("Tests.Pad.MovingNow");
        try
        {
            var hz = await XInputPad.MeasurePollingHzAsync(_slot, 4000, CancellationToken.None);
            PadResult = hz < 20 ? T("Tests.Pad.HzNone") : T("Tests.Pad.Hz", hz.ToString("0"));
        }
        catch (Exception ex)
        {
            PadResult = T("Tests.Failed", ex.Message);
        }
        finally
        {
            PadBusy = false;
        }
    }

    private async Task MeasureDriftAsync()
    {
        PadBusy = true;
        PadResult = T("Tests.Pad.HandsOff");
        try
        {
            var (left, right) = await XInputPad.MeasureDriftAsync(_slot, 3000, CancellationToken.None);
            var worst = Math.Max(left, right);
            var suggested = (int)Math.Ceiling(worst * 100 * 1.25);
            PadResult = worst < 0.03
                ? T("Tests.Pad.DriftNone", (left * 100).ToString("0.0"), (right * 100).ToString("0.0"))
                : T("Tests.Pad.Drift", (left * 100).ToString("0.0"), (right * 100).ToString("0.0"), Math.Max(suggested, 5));
        }
        catch (Exception ex)
        {
            PadResult = T("Tests.Failed", ex.Message);
        }
        finally
        {
            PadBusy = false;
        }
    }

    // ------------------------------------------------------------------ disco

    private bool _diskBusy;
    private string _diskStatus = string.Empty;

    public ObservableCollection<string> Drives { get; } = new();
    public string? SelectedDrive { get; set; }
    public AsyncRelayCommand RunDiskCommand { get; }
    public ObservableCollection<TestLine> DiskLines { get; } = new();
    public bool DiskBusy { get => _diskBusy; private set { if (SetProperty(ref _diskBusy, value)) RunDiskCommand.NotifyCanExecuteChanged(); } }
    public string DiskStatus { get => _diskStatus; private set => SetProperty(ref _diskStatus, value); }

    private async Task RunDiskAsync()
    {
        if (SelectedDrive is null)
            return;

        DiskBusy = true;
        DiskLines.Clear();
        try
        {
            var step = new Progress<string>(s => DiskStatus = T($"Tests.Disk.Step.{s}"));
            var result = await DiskBenchmark.RunAsync(SelectedDrive, step, CancellationToken.None);

            Brush Rate(double value, double okAt, double goodAt) => value >= goodAt ? Good : value >= okAt ? Warn : Bad;

            DiskLines.Add(new TestLine("", T("Tests.Disk.Write", result.SeqWriteMBs.ToString("0")), Rate(result.SeqWriteMBs, 150, 450)));
            DiskLines.Add(new TestLine("", T("Tests.Disk.Read", result.SeqReadMBs.ToString("0")), Rate(result.SeqReadMBs, 200, 500)));
            DiskLines.Add(new TestLine("", T("Tests.Disk.Random", result.RandomReadIops.ToString("0"), result.RandomReadLatencyMs.ToString("0.000")), Rate(result.RandomReadIops, 1500, 8000)));
            DiskStatus = T("Tests.Disk.Done", result.Drive, DiskKind(result));
            ChangeLog.Info(T("Log.DiskTest", result.Drive, result.SeqReadMBs.ToString("0")));
        }
        catch (Exception ex)
        {
            DiskStatus = T("Tests.Failed", ex.Message);
        }
        finally
        {
            DiskBusy = false;
        }
    }

    private string DiskKind(DiskResult r) =>
        r.SeqReadMBs > 2000 ? T("Tests.Disk.Nvme") : r.SeqReadMBs > 350 ? T("Tests.Disk.Ssd") : T("Tests.Disk.Hdd");

    // ------------------------------------------------------------------ memoria (diagnóstico de Windows)

    private bool _memoryLoaded;
    private bool _memoryBusy;
    private string _memoryStatus = string.Empty;
    private Brush _memoryBrush = Muted;
    private string _memoryGlyph = "\uE946";

    public RelayCommand LaunchMemoryCommand { get; }
    public AsyncRelayCommand RefreshMemoryCommand { get; }
    public bool MemoryBusy { get => _memoryBusy; private set { if (SetProperty(ref _memoryBusy, value)) RefreshMemoryCommand.NotifyCanExecuteChanged(); } }
    public string MemoryStatus { get => _memoryStatus; private set => SetProperty(ref _memoryStatus, value); }
    public Brush MemoryBrush { get => _memoryBrush; private set => SetProperty(ref _memoryBrush, value); }
    public string MemoryGlyph { get => _memoryGlyph; private set => SetProperty(ref _memoryGlyph, value); }

    private void LaunchMemory()
    {
        if (!MemoryTest.Launch())
        {
            MemoryStatus = T("Tests.Memory.LaunchFailed");
            MemoryBrush = Bad;
            MemoryGlyph = "\uE711";
            return;
        }

        ChangeLog.Info(T("Log.MemoryTest"));
    }

    private async Task RefreshMemoryAsync()
    {
        MemoryBusy = true;
        try
        {
            var last = await Task.Run(MemoryTest.ReadLast);
            _memoryLoaded = true;
            var when = last?.Time.ToString("g", System.Globalization.CultureInfo.CurrentUICulture) ?? string.Empty;
            (MemoryGlyph, MemoryBrush, MemoryStatus) = last?.Outcome switch
            {
                MemoryTestOutcome.NoErrors => ("\uE73E", Good, T("Tests.Memory.Ok", when)),
                MemoryTestOutcome.Errors => ("\uE711", Bad, T("Tests.Memory.Errors", when)),
                MemoryTestOutcome.Other => ("\uE7BA", Warn, T("Tests.Memory.Other", when)),
                _ => ("\uE946", Muted, T("Tests.Memory.Never")),
            };
        }
        finally
        {
            MemoryBusy = false;
        }
    }

    // ------------------------------------------------------------------ reflejos

    private readonly DispatcherTimer _reflexTimer = new();
    private readonly System.Diagnostics.Stopwatch _reflexWatch = new();
    private readonly List<double> _reflexTimes = new();
    private string _reflexState = "Idle";
    private string _reflexText = string.Empty;

    public RelayCommand ReflexClickCommand { get; }

    /// <summary>Idle, Waiting (rojo), Go (verde), TooSoon o Done.</summary>
    public string ReflexState { get => _reflexState; private set { if (SetProperty(ref _reflexState, value)) OnPropertyChanged(nameof(ReflexPrompt)); } }

    public string ReflexPrompt => _reflexState switch
    {
        "Waiting" => T("Tests.Reflex.Wait"),
        "Go" => T("Tests.Reflex.Go"),
        "TooSoon" => T("Tests.Reflex.TooSoon"),
        "Done" => T("Tests.Reflex.Done"),
        _ => T("Tests.Reflex.Start"),
    };

    public string ReflexText { get => _reflexText; private set => SetProperty(ref _reflexText, value); }

    private void ReflexClick()
    {
        switch (_reflexState)
        {
            case "Idle":
            case "TooSoon":
            case "Done":
                if (_reflexState == "Done")
                    _reflexTimes.Clear();

                ReflexState = "Waiting";
                _reflexTimer.Interval = TimeSpan.FromMilliseconds(1500 + Random.Shared.Next(0, 2800));
                _reflexTimer.Start();
                break;

            case "Waiting":
                _reflexTimer.Stop();
                ReflexState = "TooSoon";
                break;

            case "Go":
                var ms = _reflexWatch.Elapsed.TotalMilliseconds;
                _reflexTimes.Add(ms);
                ReflexText = T("Tests.Reflex.Result", ms.ToString("0"), _reflexTimes.Count, _reflexTimes.Average().ToString("0"), _reflexTimes.Min().ToString("0"));
                if (_reflexTimes.Count >= 5)
                {
                    ReflexState = "Done";
                }
                else
                {
                    ReflexState = "Waiting";
                    _reflexTimer.Interval = TimeSpan.FromMilliseconds(1500 + Random.Shared.Next(0, 2800));
                    _reflexTimer.Start();
                }

                break;
        }
    }
}
