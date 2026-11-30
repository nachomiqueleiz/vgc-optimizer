using WinForge.Views;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using WinForge.Core.Common;
using WinForge.Core.Memory;
using WinForge.Core.Monitor;
using WinForge.Core.Platform;
using WinForge.Services;

namespace WinForge.ViewModels;

public sealed class CoreItem : LocalizedObject
{
    private double _percent;

    public CoreItem(int index) => Index = index;

    public int Index { get; }
    public string Label => $"CPU {Index}";

    public double Percent
    {
        get => _percent;
        set
        {
            if (SetProperty(ref _percent, value))
                OnPropertyChanged(nameof(PercentText));
        }
    }

    public string PercentText => $"{_percent:0}%";
}

public sealed record TopProcess(string Name, string Value);

/// <summary>Pestaña de la vista Monitor (Resumen / Hardware).</summary>
public sealed class MonitorTab : LocalizedObject
{
    public MonitorTab(string key, string glyph)
    {
        Key = key;
        Glyph = glyph;
    }

    public string Key { get; }
    public string Glyph { get; }
    public string Title => T($"Mon.Tab.{Key}");
}

/// <summary>
/// Vista "Monitor". "Resumen": CPU por núcleo, RAM, GPU, disco y red en tiempo real con gráficas de 60 segundos.
/// "Hardware": todos los sensores del equipo (temperaturas, frecuencias, consumo, ventiladores, tensiones…) y latencia de red.
/// </summary>
public sealed class MonitorViewModel : LocalizedObject, IActivatable
{
    private const int History = 60;

    private readonly SystemSensors _sensors = new();
    private readonly ProcessSampler _processes = new();
    private readonly HardwareSensors _hardware = new();
    private readonly LatencyProbe _latency = new();
    private readonly object _hardwareGate = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Queue<double> _cpu = new(), _ram = new(), _gpu = new(), _disk = new(), _down = new(), _up = new(), _irq = new();
    private readonly Queue<double> _cpuTemp = new(), _gpuTemp = new(), _ping = new();

    private bool _sampling;
    private bool _active;
    private bool _pinging;
    private bool _hardwareOpening;
    private bool _hardwareReady;
    private Task _closeTask = Task.CompletedTask;
    private int _tick;
    private MonitorSample? _last;
    private MonitorTab _selectedTab;
    private SensorItem[] _flat = Array.Empty<SensorItem>();
    private bool _showAll;
    private bool _hardwareLoading;
    private string _hardwareError = string.Empty;
    private bool _cpuSensorsMissing;
    private bool _pawnIoInstalled;
    private string _driverStatus = string.Empty;
    private bool _driverBusy;
    private LatencySample? _latencySample;

    public MonitorViewModel()
    {
        for (var i = 0; i < Math.Min(Environment.ProcessorCount, 64); i++)
            Cores.Add(new CoreItem(i));

        Tabs = new ObservableCollection<MonitorTab> { new("Summary", ""), new("Hardware", "") };
        _selectedTab = Tabs[0];

        InstallDriverCommand = new AsyncRelayCommand(InstallDriverAsync, () => !_driverBusy && !_pawnIoInstalled);

        _timer.Tick += async (_, _) => await SampleAsync();
    }

    public ObservableCollection<CoreItem> Cores { get; } = new();
    public ObservableCollection<TopProcess> TopCpu { get; } = new();
    public ObservableCollection<TopProcess> TopRam { get; } = new();

    // ----------------------------------------------------------------- pestañas

    public ObservableCollection<MonitorTab> Tabs { get; }

    public MonitorTab SelectedTab
    {
        get => _selectedTab;
        set
        {
            if (value is null || !SetProperty(ref _selectedTab, value))
                return;

            OnPropertyChanged(nameof(ShowSummary));
            OnPropertyChanged(nameof(ShowHardware));
            _ = EnsureHardwareAsync();
            if (!ShowHardware)
                CloseHardware();
        }
    }

    public bool ShowSummary => _selectedTab.Key == "Summary";
    public bool ShowHardware => _selectedTab.Key == "Hardware";

    // Series para los gráficos
    public IReadOnlyList<double> CpuSeries { get; private set; } = Array.Empty<double>();
    public IReadOnlyList<double> RamSeries { get; private set; } = Array.Empty<double>();
    public IReadOnlyList<double> GpuSeries { get; private set; } = Array.Empty<double>();
    public IReadOnlyList<double> DiskSeries { get; private set; } = Array.Empty<double>();
    public IReadOnlyList<double> DownSeries { get; private set; } = Array.Empty<double>();
    public IReadOnlyList<double> UpSeries { get; private set; } = Array.Empty<double>();
    public IReadOnlyList<double> InterruptSeries { get; private set; } = Array.Empty<double>();
    public IReadOnlyList<double> CpuTempSeries { get; private set; } = Array.Empty<double>();
    public IReadOnlyList<double> GpuTempSeries { get; private set; } = Array.Empty<double>();
    public IReadOnlyList<double> PingSeries { get; private set; } = Array.Empty<double>();

    // Textos
    /// <summary>Mientras llega la primera lectura (tarda un poco la primera vez) se ve "Cargando…" en vez de guiones.</summary>
    public string LoadingText => T("Mon.Loading");
    public bool IsSummaryLoading => _last is null;

    public string CpuText => _last is null ? LoadingText : $"{_last.CpuPercent:0}%";
    public string InterruptText => _last is null ? LoadingText : $"{_last.InterruptPercent:0.00}%";
    public string RamText => _last is null ? LoadingText : $"{ByteFormat.Format(_last.RamUsedBytes)} / {ByteFormat.Format(_last.RamTotalBytes)}  ({_last.RamPercent:0}%)";
    public string RamPercentText => _last is null ? LoadingText : $"{_last.RamPercent:0}%";

    public bool HasGpu => _last?.Gpu is not null;

    /// <summary>"Sin datos de la gráfica" solo cuando ya hubo una lectura y no trajo GPU (no mientras todavía carga).</summary>
    public bool HasNoGpuData => _last is not null && _last.Gpu is null;
    public string GpuName => _last?.Gpu?.Name ?? "GPU";
    public string GpuUsageText => _last is null ? LoadingText : _last.Gpu?.UsagePercent is { } u ? $"{u:0}%" : "—";
    public string GpuDetailText
    {
        get
        {
            var gpu = _last?.Gpu;
            if (gpu is null)
                return string.Empty;

            var parts = new List<string>();
            if (gpu.TemperatureC is { } t) parts.Add($"{t:0} °C");
            if (gpu.VramUsedMb is { } used)
                parts.Add(gpu.VramTotalMb is { } total ? $"VRAM {used / 1024:0.0} / {total / 1024:0.0} GB" : $"VRAM {used / 1024:0.0} GB");
            if (gpu.PowerWatts is { } w) parts.Add($"{w:0} W");
            return string.Join("  ·  ", parts);
        }
    }

    public bool HasDisk => _last?.DiskPercent is not null;
    public string DiskText => _last is null ? LoadingText : _last.DiskPercent is { } d ? $"{d:0}%" : "—";
    public string DownText => _last is null ? LoadingText : FormatRate(_last.NetDownBytesPerSecond);
    public string UpText => _last is null ? LoadingText : FormatRate(_last.NetUpBytesPerSecond);

    private static string FormatRate(double bytesPerSecond) =>
        bytesPerSecond >= 1024 * 1024 ? $"{bytesPerSecond / (1024 * 1024):0.0} MB/s" : $"{bytesPerSecond / 1024:0} KB/s";

    // ------------------------------------------------------------------ hardware

    public ObservableCollection<HardwareGroupItem> HardwareGroups { get; } = new();
    public ObservableCollection<StatTile> Tiles { get; } = new();

    public bool HardwareLoading { get => _hardwareLoading; private set => SetProperty(ref _hardwareLoading, value); }
    public string HardwareError { get => _hardwareError; private set => SetProperty(ref _hardwareError, value); }

    /// <summary>La CPU no da temperaturas: se explica por qué y se ofrece instalar el controlador de sensores.</summary>
    public bool CpuSensorsMissing { get => _cpuSensorsMissing; private set => SetProperty(ref _cpuSensorsMissing, value); }

    public bool PawnIoInstalled
    {
        get => _pawnIoInstalled;
        private set
        {
            if (SetProperty(ref _pawnIoInstalled, value))
            {
                OnPropertyChanged(nameof(CanInstallDriver));
                InstallDriverCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public bool CanInstallDriver => !_pawnIoInstalled;
    public string DriverStatus { get => _driverStatus; private set => SetProperty(ref _driverStatus, value); }
    public AsyncRelayCommand InstallDriverCommand { get; }

    public bool HasCpuTemp => Tiles.Any(t => t.LabelKey == "Mon.Tile.CpuTemp" && t.SensorIndex is not null);
    public bool HasGpuTemp => Tiles.Any(t => t.LabelKey == "Mon.Tile.GpuTemp" && t.SensorIndex is not null);
    public bool HasHardware => HardwareGroups.Count > 0;

    /// <summary>Mostrar también los sensores de detalle (motores internos de la GPU, tensiones por núcleo…).</summary>
    public bool ShowAllSensors
    {
        get => _showAll;
        set
        {
            if (!SetProperty(ref _showAll, value))
                return;

            foreach (var item in _flat)
                item.IsVisible = !item.Info.Advanced || value;

            foreach (var section in HardwareGroups.SelectMany(g => g.Sections))
                section.RefreshVisibility();
        }
    }

    // Latencia
    public string PingText => _latencySample?.LastMs is { } ms ? $"{ms:0} ms" : _latencySample is null ? LoadingText : T("Mon.Ping.Lost");
    public string PingAverageText => _latencySample?.AverageMs is { } ms ? $"{ms:0.0} ms" : _latencySample is null ? LoadingText : "—";
    public string JitterText => _latencySample?.JitterMs is { } ms ? $"{ms:0.0} ms" : _latencySample is null ? LoadingText : "—";
    public string LossText => _latencySample is { } s ? $"{s.LossPercent:0}%" : LoadingText;
    public string PingHost => _latencySample?.Host ?? PingTarget;
    public bool HasLatency => _latencySample is not null;

    private static string PingTarget
    {
        get
        {
            var first = SettingsService.Current.Network.PingTargets
                .Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault();

            return string.IsNullOrWhiteSpace(first) ? "1.1.1.1" : first;
        }
    }

    // ------------------------------------------------------------------ activación

    /// <summary>Solo se leen sensores mientras la pestaña está en pantalla: oculta en la bandeja no consume nada.</summary>
    public void SetActive(bool active)
    {
        _active = active;
        if (active)
        {
            _timer.Start();
            _ = SampleAsync();
            _ = EnsureHardwareAsync();
        }
        else
        {
            _timer.Stop();
            CloseHardware();
        }
    }

    private async Task SampleAsync()
    {
        if (_sampling)
            return;

        _sampling = true;
        try
        {
            var withProcesses = _tick++ % 2 == 0;
            var withHardware = _hardwareReady && ShowHardware;

            var (sample, processes, hardware) = await Task.Run(() =>
            {
                var s = _sensors.Sample();
                var p = withProcesses ? _processes.Sample() : null;
                SensorValue[]? h = null;
                if (withHardware)
                {
                    lock (_hardwareGate)
                        h = _hardware.IsOpen ? _hardware.Update() : null;
                }

                return (s, p, h);
            });

            _last = sample;
            Push(_cpu, sample.CpuPercent);
            Push(_ram, sample.RamPercent);
            Push(_gpu, sample.Gpu?.UsagePercent ?? 0);
            Push(_disk, sample.DiskPercent ?? 0);
            Push(_down, sample.NetDownBytesPerSecond / (1024 * 1024));
            Push(_up, sample.NetUpBytesPerSecond / (1024 * 1024));
            Push(_irq, sample.InterruptPercent);

            CpuSeries = _cpu.ToArray();
            RamSeries = _ram.ToArray();
            GpuSeries = _gpu.ToArray();
            DiskSeries = _disk.ToArray();
            DownSeries = _down.ToArray();
            UpSeries = _up.ToArray();
            InterruptSeries = _irq.ToArray();

            for (var i = 0; i < Cores.Count && i < sample.CorePercents.Length; i++)
                Cores[i].Percent = sample.CorePercents[i];

            if (processes is not null)
                UpdateTop(processes);

            if (hardware is not null && _hardwareReady)
                ApplyHardware(hardware);

            if (withHardware)
                _ = PingAsync();

            OnPropertyChanged(string.Empty);
        }
        finally
        {
            _sampling = false;
        }
    }

    private void UpdateTop(List<ProcInfo> processes)
    {
        // Procesos con el mismo nombre (p. ej. varios msedge) se suman: es lo que el usuario entiende por "programa".
        var grouped = processes.Where(p => p.Pid > 4)
            .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => (Name: g.Key, Cpu: g.Sum(p => p.CpuPercent), Ram: g.Sum(p => p.WorkingSetBytes)))
            .ToList();

        TopCpu.Clear();
        foreach (var p in grouped.OrderByDescending(g => g.Cpu).Take(5))
            TopCpu.Add(new TopProcess(p.Name, $"{p.Cpu:0.0}%"));

        TopRam.Clear();
        foreach (var p in grouped.OrderByDescending(g => g.Ram).Take(5))
            TopRam.Add(new TopProcess(p.Name, ByteFormat.Format((ulong)p.Ram)));
    }

    private static void Push(Queue<double> queue, double value)
    {
        queue.Enqueue(value);
        while (queue.Count > History)
            queue.Dequeue();
    }

    // ------------------------------------------------------- hardware: abrir y leer

    /// <summary>Abre los sensores la primera vez que se muestra la pestaña Hardware (tarda un par de segundos; se hace en segundo plano).</summary>
    private async Task EnsureHardwareAsync()
    {
        if (!_active || !ShowHardware || _hardwareReady || _hardwareOpening)
            return;

        _hardwareOpening = true;
        HardwareLoading = true;
        HardwareError = string.Empty;
        try
        {
            await _closeTask;
            var result = await Task.Run(() =>
            {
                lock (_hardwareGate)
                {
                    _hardware.Open();
                    return (_hardware.Hardware, _hardware.CpuSensorsMissing, HardwareSensors.PawnIoInstalled);
                }
            });

            // Si mientras abría se cambió de pestaña o se salió de la vista, se cierra otra vez sin mostrar nada.
            if (!_active || !ShowHardware)
            {
                CloseHardware();
                return;
            }

            BuildHardware(result.Hardware);
            CpuSensorsMissing = result.CpuSensorsMissing;
            PawnIoInstalled = result.Item3;
            _hardwareReady = true;
            _ = SampleAsync();
        }
        catch (Exception ex)
        {
            HardwareError = $"{T("Mon.Hw.OpenFailed")} {ex.Message}";
            ChangeLog.Error(HardwareError);
        }
        finally
        {
            _hardwareOpening = false;
            HardwareLoading = false;
        }
    }

    private void CloseHardware()
    {
        if (!_hardwareReady && !_hardwareOpening)
            return;

        _hardwareReady = false;

        // El cierre se encadena: si enseguida se vuelve a abrir, la apertura espera a que termine este cierre.
        var previous = _closeTask;
        _closeTask = Task.Run(async () =>
        {
            await previous;
            lock (_hardwareGate)
                _hardware.Close();
        });

        HardwareGroups.Clear();
        Tiles.Clear();
        _flat = Array.Empty<SensorItem>();
        _cpuTemp.Clear();
        _gpuTemp.Clear();
        _ping.Clear();
        CpuTempSeries = GpuTempSeries = PingSeries = Array.Empty<double>();
        NotifyHardwareProperties();
    }

    private void NotifyHardwareProperties()
    {
        OnPropertyChanged(nameof(HasCpuTemp));
        OnPropertyChanged(nameof(HasGpuTemp));
        OnPropertyChanged(nameof(HasHardware));
    }

    private static readonly SensorKind[] SectionOrder =
    {
        SensorKind.Temperature, SensorKind.Power, SensorKind.Clock, SensorKind.Load, SensorKind.Fan, SensorKind.Voltage,
        SensorKind.Current, SensorKind.DataGb, SensorKind.DataMb, SensorKind.Throughput, SensorKind.Level, SensorKind.Control,
        SensorKind.Factor, SensorKind.Other,
    };

    private void BuildHardware(IReadOnlyList<HardwareInfo> hardware)
    {
        HardwareGroups.Clear();
        Tiles.Clear();

        var total = hardware.Count == 0 ? 0 : hardware.Max(h => h.FirstIndex + h.Sensors.Count);
        _flat = new SensorItem[total];

        foreach (var info in hardware)
        {
            var items = new List<(SensorKind Kind, SensorItem Item)>();
            for (var i = 0; i < info.Sensors.Count; i++)
            {
                var item = new SensorItem(info.Sensors[i], _showAll);
                _flat[info.FirstIndex + i] = item;
                items.Add((info.Sensors[i].Kind, item));
            }

            var sections = SectionOrder
                .Select(kind => new SensorSection(kind, items.Where(x => x.Kind == kind).Select(x => x.Item)))
                .Where(s => s.Items.Count > 0)
                .ToList();

            foreach (var section in sections)
                section.RefreshVisibility();

            HardwareGroups.Add(new HardwareGroupItem(info, sections));
        }

        BuildTiles(hardware);
        NotifyHardwareProperties();
    }

    private void BuildTiles(IReadOnlyList<HardwareInfo> hardware)
    {
        int? Find(HardwareKind kind, SensorKind sensorKind, bool fallbackToFirst, params string[] names)
        {
            foreach (var group in hardware.Where(h => h.Kind == kind))
            {
                foreach (var name in names)
                {
                    for (var i = 0; i < group.Sensors.Count; i++)
                    {
                        if (group.Sensors[i].Kind == sensorKind && group.Sensors[i].Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                            return group.FirstIndex + i;
                    }
                }

                if (fallbackToFirst)
                {
                    for (var i = 0; i < group.Sensors.Count; i++)
                    {
                        if (group.Sensors[i].Kind == sensorKind)
                            return group.FirstIndex + i;
                    }
                }
            }

            return null;
        }

        var hasCpu = hardware.Any(h => h.Kind == HardwareKind.Cpu);
        var candidates = new List<StatTile>
        {
            new("Mon.Tile.CpuTemp", SensorKind.Temperature, Find(HardwareKind.Cpu, SensorKind.Temperature, true, "Core (Tctl/Tdie)", "CPU Package", "Core Max", "Core Average")),
            new("Mon.Tile.CpuPower", SensorKind.Power, Find(HardwareKind.Cpu, SensorKind.Power, true, "Package", "CPU Package")),
            new("Mon.Tile.CpuClock", SensorKind.Clock, Find(HardwareKind.Cpu, SensorKind.Clock, true, "Cores (Average)", "CPU Core #1")),
            new("Mon.Tile.GpuTemp", SensorKind.Temperature, Find(HardwareKind.Gpu, SensorKind.Temperature, true, "GPU Core")),
            new("Mon.Tile.GpuHotspot", SensorKind.Temperature, Find(HardwareKind.Gpu, SensorKind.Temperature, false, "GPU Hot Spot")),
            new("Mon.Tile.GpuPower", SensorKind.Power, Find(HardwareKind.Gpu, SensorKind.Power, true, "GPU Package", "GPU Power")),
            new("Mon.Tile.GpuClock", SensorKind.Clock, Find(HardwareKind.Gpu, SensorKind.Clock, true, "GPU Core")),
            new("Mon.Tile.GpuMemClock", SensorKind.Clock, Find(HardwareKind.Gpu, SensorKind.Clock, false, "GPU Memory")),
            new("Mon.Tile.GpuFan", SensorKind.Fan, Find(HardwareKind.Gpu, SensorKind.Fan, true, "GPU Fan")),
            new("Mon.Tile.GpuLoad", SensorKind.Load, Find(HardwareKind.Gpu, SensorKind.Load, false, "GPU Core")),
            new("Mon.Tile.GpuVram", SensorKind.DataMb, Find(HardwareKind.Gpu, SensorKind.DataMb, false, "GPU Memory Used", "D3D Dedicated Memory Used")),
            new("Mon.Tile.MbTemp", SensorKind.Temperature, Find(HardwareKind.Motherboard, SensorKind.Temperature, false, "Motherboard", "System")),
        };

        // Se muestra lo que el equipo realmente tiene; la temperatura de la CPU se deja siempre (si falta, se explica por qué).
        foreach (var tile in candidates.Where(t => t.SensorIndex is not null || (hasCpu && t.LabelKey == "Mon.Tile.CpuTemp")))
            Tiles.Add(tile);
    }

    private void ApplyHardware(SensorValue[] values)
    {
        for (var i = 0; i < _flat.Length && i < values.Length; i++)
            _flat[i]?.Update(values[i]);

        foreach (var tile in Tiles)
            tile.Update(values);

        var cpuTemp = Tiles.FirstOrDefault(t => t.LabelKey == "Mon.Tile.CpuTemp")?.Current;
        var gpuTemp = Tiles.FirstOrDefault(t => t.LabelKey == "Mon.Tile.GpuTemp")?.Current;
        if (cpuTemp is { } c) Push(_cpuTemp, c);
        if (gpuTemp is { } g) Push(_gpuTemp, g);
        CpuTempSeries = _cpuTemp.ToArray();
        GpuTempSeries = _gpuTemp.ToArray();
    }

    private async Task PingAsync()
    {
        if (_pinging)
            return;

        _pinging = true;
        try
        {
            var sample = await _latency.ProbeAsync(PingTarget);
            if (!ShowHardware || !_active)
                return;

            _latencySample = sample;
            Push(_ping, sample.LastMs ?? 0);
            PingSeries = _ping.ToArray();
            OnPropertyChanged(nameof(PingText));
            OnPropertyChanged(nameof(PingAverageText));
            OnPropertyChanged(nameof(JitterText));
            OnPropertyChanged(nameof(LossText));
            OnPropertyChanged(nameof(PingHost));
            OnPropertyChanged(nameof(HasLatency));
            OnPropertyChanged(nameof(PingSeries));
        }
        finally
        {
            _pinging = false;
        }
    }

    // ----------------------------------------------------- controlador de sensores

    /// <summary>
    /// Instala PawnIO (controlador firmado que usan LibreHardwareMonitor y otras herramientas para leer los sensores de la CPU)
    /// con winget. Pide confirmación antes: es un controlador del sistema y el usuario debe saberlo.
    /// </summary>
    private async Task InstallDriverAsync()
    {
        var answer = Dialogs.Show(T("Mon.Driver.Confirm"), T("Common.ConfirmTitle"), MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
            return;

        if (!SystemMetrics.IsElevated)
        {
            DriverStatus = T("Mon.Driver.NeedsAdmin");
            return;
        }

        _driverBusy = true;
        InstallDriverCommand.NotifyCanExecuteChanged();
        DriverStatus = T("Mon.Driver.Installing");
        try
        {
            var result = await Task.Run(() => ProcessRunner.Run("winget.exe",
                new[] { "install", "--id", "namazso.PawnIO", "-e", "--silent", "--accept-source-agreements", "--accept-package-agreements" }, 300000,
                System.Text.Encoding.UTF8));

            if (result.Success && HardwareSensors.PawnIoInstalled)
            {
                ChangeLog.Info(T("Log.DriverInstalled"));
                DriverStatus = T("Mon.Driver.Done");
                await ReopenHardwareAsync();
            }
            else
            {
                DriverStatus = $"{T("Mon.Driver.Failed")} {result.Output}".Trim();
                ChangeLog.Error(DriverStatus);
            }
        }
        catch (System.ComponentModel.Win32Exception)
        {
            DriverStatus = T("Mon.Driver.NoWinget");
        }
        finally
        {
            _driverBusy = false;
            InstallDriverCommand.NotifyCanExecuteChanged();
        }
    }

    private async Task ReopenHardwareAsync()
    {
        CloseHardware();
        await Task.Delay(500);
        await EnsureHardwareAsync();
    }

    public void Dispose()
    {
        _sensors.Dispose();
        _latency.Dispose();
        lock (_hardwareGate)
            _hardware.Dispose();
    }
}
