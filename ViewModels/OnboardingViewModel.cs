using System.Collections.ObjectModel;
using System.Windows.Media;
using CommunityToolkit.Mvvm.Input;
using WinForge.Core.Check;
using WinForge.Core.Common;
using WinForge.Core.Drivers;
using WinForge.Core.Platform;
using WinForge.Core.Profiles;
using WinForge.Services;

namespace WinForge.ViewModels;

/// <summary>Una opción de «¿para qué usas tu PC?» en el asistente de bienvenida.</summary>
public sealed class MotiveOption : LocalizedObject
{
    private readonly Func<string> _selected;

    public MotiveOption(string key, string glyph, string profileId, Func<string> selected)
    {
        _selected = selected;
        Key = key;
        Glyph = glyph;
        ProfileId = profileId;
    }

    public string Key { get; }
    public string Glyph { get; }
    public string ProfileId { get; }
    public bool IsSelected => _selected() == Key;
    public string Title => T($"Welcome.Motive.{Key}");
    public string Description => T($"Welcome.Motive.{Key}.Desc");
    public void Refresh() => OnPropertyChanged(nameof(IsSelected));
}

/// <summary>
/// Primera vez en la app: bienvenida, escaneo real del equipo (hardware y los mismos chequeos de «Chequeo del PC»), elección del uso y aplicación
/// del perfil recomendado con punto de restauración. También el recorrido guiado por las secciones y los consejos «¿Sabías que…?» del Inicio.
/// </summary>
public sealed class OnboardingViewModel : LocalizedObject
{
    private static readonly Brush Good = Frozen(0x34, 0xD3, 0x99);
    private static readonly Brush Warn = Frozen(0xF5, 0xA5, 0x24);
    private static readonly Brush Info = Frozen(0xA7, 0x8B, 0xFA);
    private static readonly Brush Muted = Frozen(0x9A, 0x9A, 0xA8);

    private static Brush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    /// <summary>Secciones por las que pasa el recorrido, en orden.</summary>
    private static readonly string[] TourKeys = { "Home", "Check", "Tweaks", "Profiles", "GameMode", "Overlay", "Repair", "Tests", "Catalog", "Settings" };

    /// <summary>Consejos: (clave de texto, sección a la que lleva).</summary>
    private static readonly (string Key, string Nav)[] Tips =
    {
        ("Check", "Check"), ("Profiles", "Profiles"), ("Overlay", "Overlay"), ("Repair", "Repair"), ("Regions", "Network"), ("Hubs", "Drivers"),
        ("Tests", "Tests"), ("Crosshair", "Crosshair"), ("Catalog", "Catalog"), ("Apps", "AppTuning"), ("GameServices", "GameMode"), ("Update", "Settings"),
    };

    private readonly ProfilesViewModel _profiles;
    private int _step;
    private bool _open;
    private bool _scanning;
    private double _scanProgress;
    private string _scanSummary = string.Empty;
    private string _selectedMotive = string.Empty;
    private bool _touring;
    private int _tourIndex;
    private int _tipIndex;
    private bool _busy;
    private string _applyStatus = string.Empty;

    public OnboardingViewModel(ProfilesViewModel profiles)
    {
        _profiles = profiles;
        Motives = new ObservableCollection<MotiveOption>
        {
            new("Gaming", "", ProfileService.GamingId, () => SelectedMotive),
            new("Streaming", "", ProfileService.StreamingId, () => SelectedMotive),
            new("Notebook", "", ProfileService.NotebookId, () => SelectedMotive),
            new("Work", "", ProfileService.ProductivityId, () => SelectedMotive),
        };

        NextCommand = new RelayCommand(GoNext);
        SkipCommand = new RelayCommand(Finish);
        ChooseMotiveCommand = new RelayCommand<MotiveOption>(m => { if (m is not null) SelectedMotive = m.Key; });
        ApplyCommand = new AsyncRelayCommand(ApplyAsync, () => !_busy && SelectedMotive.Length > 0);
        JustLookCommand = new RelayCommand(() => { Finish(); StartTour(); });
        StartTourCommand = new RelayCommand(StartTour);
        TourNextCommand = new RelayCommand(() => MoveTour(1));
        TourBackCommand = new RelayCommand(() => MoveTour(-1), () => _tourIndex > 0);
        TourCloseCommand = new RelayCommand(() => { Touring = false; Navigator.Go?.Invoke("Home"); });

        NextTipCommand = new RelayCommand(() => { _tipIndex = (_tipIndex + 1) % Tips.Length; RefreshTip(); });
        GoTipCommand = new RelayCommand(() => Navigator.Go?.Invoke(Tips[_tipIndex].Nav));
        HideTipsCommand = new RelayCommand(() =>
        {
            SettingsService.Current.General.ShowTips = false;
            SettingsService.Save();
            RefreshTip();
        });

        // Un consejo distinto cada día.
        _tipIndex = (int)((DateTime.Now.Date - new DateTime(2026, 1, 1)).TotalDays % Tips.Length);
    }

    public ObservableCollection<MotiveOption> Motives { get; }
    public ObservableCollection<TestLine> ScanLines { get; } = new();

    public RelayCommand NextCommand { get; }
    public RelayCommand SkipCommand { get; }
    public RelayCommand<MotiveOption> ChooseMotiveCommand { get; }
    public AsyncRelayCommand ApplyCommand { get; }
    public RelayCommand JustLookCommand { get; }
    public RelayCommand StartTourCommand { get; }
    public RelayCommand TourNextCommand { get; }
    public RelayCommand TourBackCommand { get; }
    public RelayCommand TourCloseCommand { get; }
    public RelayCommand NextTipCommand { get; }
    public RelayCommand GoTipCommand { get; }
    public RelayCommand HideTipsCommand { get; }

    // ------------------------------------------------------------------ asistente

    public bool IsOpen { get => _open; private set { if (SetProperty(ref _open, value)) OnPropertyChanged(nameof(ShowTip)); } }
    public bool Step0 => _step == 0;
    public bool Step1 => _step == 1;
    public bool Step2 => _step == 2;
    public bool Scanning { get => _scanning; private set => SetProperty(ref _scanning, value); }
    public double ScanProgress { get => _scanProgress; private set => SetProperty(ref _scanProgress, value); }
    public string ScanSummary { get => _scanSummary; private set => SetProperty(ref _scanSummary, value); }
    public bool ScanDone => _step == 1 && !_scanning && ScanLines.Count > 0;
    public string ApplyStatus { get => _applyStatus; private set => SetProperty(ref _applyStatus, value); }

    public string SelectedMotive
    {
        get => _selectedMotive;
        private set
        {
            if (SetProperty(ref _selectedMotive, value))
            {
                OnPropertyChanged(nameof(SelectedMotiveText));
                ApplyCommand.NotifyCanExecuteChanged();
                foreach (var m in Motives)
                    m.Refresh();
            }
        }
    }

    public string SelectedMotiveText => SelectedMotive.Length == 0 ? string.Empty : T("Welcome.Apply", T($"Welcome.Motive.{SelectedMotive}"));

    public string RecommendedMotive => SystemMetrics.IsLaptop ? "Notebook" : "Gaming";

    /// <summary>Primera vez que se ve la ventana: abre la bienvenida. Después nunca más (se puede repetir desde Ajustes).</summary>
    public void StartIfFirstRun()
    {
        if (SettingsService.Current.General.OnboardingDone || IsOpen)
            return;

        _step = 0;
        IsOpen = true;
        RaiseSteps();
    }

    /// <summary>Volver a ver la bienvenida (botón de Ajustes).</summary>
    public void Restart()
    {
        ScanLines.Clear();
        ScanSummary = string.Empty;
        SelectedMotive = string.Empty;
        ApplyStatus = string.Empty;
        _step = 0;
        IsOpen = true;
        RaiseSteps();
    }

    private void RaiseSteps()
    {
        OnPropertyChanged(nameof(Step0));
        OnPropertyChanged(nameof(Step1));
        OnPropertyChanged(nameof(Step2));
        OnPropertyChanged(nameof(ScanDone));
    }

    private void GoNext()
    {
        if (_step == 0)
        {
            _step = 1;
            RaiseSteps();
            _ = ScanAsync();
        }
        else if (_step == 1)
        {
            // Se sugiere el uso según el equipo (portátil o sobremesa).
            if (SelectedMotive.Length == 0)
                SelectedMotive = RecommendedMotive;

            _step = 2;
            RaiseSteps();
        }
    }

    private void Finish()
    {
        IsOpen = false;
        SettingsService.Current.General.OnboardingDone = true;
        SettingsService.Save();
        RefreshTip();
    }

    /// <summary>Escaneo real: nombres de procesador, gráfica y RAM, tipo de disco y los mismos chequeos de «Chequeo del PC», uno a uno.</summary>
    private async Task ScanAsync()
    {
        if (Scanning)
            return;

        Scanning = true;
        ScanProgress = 0;
        ScanLines.Clear();
        ScanSummary = T("Welcome.Scanning");
        try
        {
            var cpu = await Task.Run(VendorDrivers.ReadCpu);
            AddLine("", T("Welcome.Scan.Cpu", cpu?.Name ?? "—"), Info);
            ScanProgress = 0.1;

            var gpus = await Task.Run(VendorDrivers.ReadGpus);
            AddLine("", T("Welcome.Scan.Gpu", gpus.Count == 0 ? "—" : string.Join(", ", gpus.Select(g => g.Name))), Info);
            ScanProgress = 0.2;

            var ram = await Task.Run(TotalRamGb);
            AddLine("", T("Welcome.Scan.Ram", ram.ToString("0")), Info);
            AddLine(SystemMetrics.IsLaptop ? "" : "", T(SystemMetrics.IsLaptop ? "Welcome.Scan.Laptop" : "Welcome.Scan.Desktop"), Info);
            ScanProgress = 0.3;

            var specs = ConfigCheck.All;
            var warnings = 0;
            for (var i = 0; i < specs.Count; i++)
            {
                var spec = specs[i];
                CheckResult result;
                try
                {
                    result = await Task.Run(spec.Run);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    result = new CheckResult(CheckState.Unknown, "Unknown");
                }

                var name = T(spec.NameKey);
                var message = result.Suffix == "Unknown" ? T("Check.Unknown") : T($"Check.{spec.Id}.{result.Suffix}", result.Args);
                switch (result.State)
                {
                    case CheckState.Good:
                        AddLine("", name, Good);
                        break;
                    case CheckState.Warning:
                        warnings++;
                        AddLine("", $"{name}: {message}", Warn);
                        break;
                    case CheckState.Info:
                        AddLine("", name, Info);
                        break;
                    default:
                        AddLine("", name, Muted);
                        break;
                }

                ScanProgress = 0.3 + 0.7 * (i + 1) / specs.Count;
            }

            ScanSummary = warnings == 0 ? T("Welcome.Scan.AllGood") : T("Welcome.Scan.Found", warnings);
            ChangeLog.Info(T("Log.WelcomeScan", warnings));
        }
        catch (Exception ex)
        {
            ScanSummary = ex.Message;
        }
        finally
        {
            Scanning = false;
            OnPropertyChanged(nameof(ScanDone));
        }
    }

    private void AddLine(string glyph, string text, Brush brush) => ScanLines.Add(new TestLine(glyph, text, brush));

    private static double TotalRamGb()
    {
        var result = ProcessRunner.RunPowerShell("[math]::Round((Get-CimInstance Win32_ComputerSystem).TotalPhysicalMemory / 1GB, 1)", 30000);
        return result.Success && double.TryParse(result.StdOut.Trim().Replace(',', '.'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var gb) ? gb : 0;
    }

    /// <summary>Aplica el perfil del uso elegido (con punto de restauración, como cualquier perfil) y pasa al recorrido.</summary>
    private async Task ApplyAsync()
    {
        var motive = Motives.FirstOrDefault(m => m.Key == SelectedMotive);
        if (motive is null)
            return;

        _busy = true;
        ApplyCommand.NotifyCanExecuteChanged();
        ApplyStatus = T("Welcome.Applying");
        try
        {
            await _profiles.ApplyBuiltInAsync(motive.ProfileId);
            ApplyStatus = string.Empty;
        }
        finally
        {
            _busy = false;
            ApplyCommand.NotifyCanExecuteChanged();
        }

        Finish();
        StartTour();
    }

    // ------------------------------------------------------------------ recorrido guiado

    public bool Touring { get => _touring; private set { if (SetProperty(ref _touring, value)) OnPropertyChanged(nameof(ShowTip)); } }

    public string TourTitle => T($"Nav.{TourKeys[_tourIndex]}");
    public string TourText => T($"Nav.{TourKeys[_tourIndex]}.Desc");
    public string TourCounter => T("Tour.Counter", _tourIndex + 1, TourKeys.Length);
    public bool TourIsLast => _tourIndex == TourKeys.Length - 1;
    public string TourNextText => T(TourIsLast ? "Tour.Finish" : "Tour.Next");

    public void StartTour()
    {
        _tourIndex = 0;
        Touring = true;
        ShowTourStep();
    }

    private void MoveTour(int delta)
    {
        var next = _tourIndex + delta;
        if (next >= TourKeys.Length)
        {
            Touring = false;
            Navigator.Go?.Invoke("Home");
            return;
        }

        _tourIndex = Math.Max(0, next);
        ShowTourStep();
    }

    private void ShowTourStep()
    {
        Navigator.Go?.Invoke(TourKeys[_tourIndex]);
        OnPropertyChanged(nameof(TourTitle));
        OnPropertyChanged(nameof(TourText));
        OnPropertyChanged(nameof(TourCounter));
        OnPropertyChanged(nameof(TourIsLast));
        OnPropertyChanged(nameof(TourNextText));
        TourBackCommand.NotifyCanExecuteChanged();
    }

    // ------------------------------------------------------------------ consejos

    public bool ShowTip => SettingsService.Current.General.ShowTips && !IsOpen && !Touring;
    public string TipText => T($"Tip.{Tips[_tipIndex].Key}");
    public string TipGoText => T("Tip.Go", T($"Nav.{Tips[_tipIndex].Nav}"));

    public void RefreshTipVisibility() => RefreshTip();

    private void RefreshTip()
    {
        OnPropertyChanged(nameof(ShowTip));
        OnPropertyChanged(nameof(TipText));
        OnPropertyChanged(nameof(TipGoText));
    }
}
