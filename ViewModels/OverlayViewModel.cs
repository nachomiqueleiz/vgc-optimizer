using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using WinForge.Core.Common;
using WinForge.Core.Monitor;
using WinForge.Core.Overlay;
using WinForge.Services;
using WinForge.Views;

namespace WinForge.ViewModels;

/// <summary>Una opción de una lista corta (esquina, disposición, cuándo mostrar, atajo).</summary>
public sealed class OverlayChoice : LocalizedObject
{
    private readonly string _prefix;

    public OverlayChoice(string prefix, string key)
    {
        _prefix = prefix;
        Key = key;
    }

    public string Key { get; }
    public string Title => T($"{_prefix}.{Key}");
    public override string ToString() => Title;
}

/// <summary>
/// Pantalla «Overlay»: activar el overlay, ver cómo queda (vista previa en vivo), elegir qué muestra, dónde y cuándo, e instalar el contador de FPS.
/// Todo lo que se cambia se aplica al instante en el overlay real.
/// </summary>
public sealed class OverlayViewModel : LocalizedObject, IActivatable
{
    private readonly OverlayService _service;
    private readonly Action _restartAsAdmin;
    private readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private bool _installing;
    private string _installText = string.Empty;

    public OverlayViewModel(OverlayService service, Action restartAsAdmin)
    {
        _service = service;
        _restartAsAdmin = restartAsAdmin;

        Corners = new ObservableCollection<OverlayChoice>(new[] { "TopLeft", "TopRight", "BottomLeft", "BottomRight" }.Select(k => new OverlayChoice("Ovl.Corner", k)));
        Layouts = new ObservableCollection<OverlayChoice>(new[] { "Vertical", "Horizontal" }.Select(k => new OverlayChoice("Ovl.Layout", k)));
        Whens = new ObservableCollection<OverlayChoice>(new[] { "Games", "Always" }.Select(k => new OverlayChoice("Ovl.When", k)));
        Hotkeys = new ObservableCollection<OverlayChoice>(new[] { "Ctrl+Shift+F10", "F9", "F10", "F11", "Ctrl+Alt+O", "None" }.Select(k => new OverlayChoice("Ovl.Hotkey", k)));

        InstallCommand = new AsyncRelayCommand(InstallAsync, () => !_installing);
        RemoveCommand = new RelayCommand(Remove, () => FrameMonitor.IsInstalled && !_installing);
        RestartAdminCommand = new RelayCommand(_restartAsAdmin);
        MoveCommand = new RelayCommand(ToggleMove);
        PresetFpsCommand = new RelayCommand(() => Preset(fpsOnly: true));
        PresetGamingCommand = new RelayCommand(() => Preset(fpsOnly: false));
        PresetFullCommand = new RelayCommand(PresetFull);

        _debounce.Tick += (_, _) =>
        {
            _debounce.Stop();
            Commit();
        };

        // La tecla de acceso rápido o un cambio de estado hacen que la pantalla se refresque.
        _service.EnabledChanged += () => OnPropertyChanged(nameof(Enabled));
        _service.StatusChanged += () => Application.Current?.Dispatcher.InvokeAsync(() => RefreshStatus());
    }

    private static OverlaySettings S => SettingsService.Current.Overlay;

    public OverlayModel Model => _service.Model;

    public ObservableCollection<OverlayChoice> Corners { get; }
    public ObservableCollection<OverlayChoice> Layouts { get; }
    public ObservableCollection<OverlayChoice> Whens { get; }
    public ObservableCollection<OverlayChoice> Hotkeys { get; }

    public AsyncRelayCommand InstallCommand { get; }
    public RelayCommand RemoveCommand { get; }
    public RelayCommand RestartAdminCommand { get; }
    public RelayCommand MoveCommand { get; }
    public RelayCommand PresetFpsCommand { get; }
    public RelayCommand PresetGamingCommand { get; }
    public RelayCommand PresetFullCommand { get; }

    // ------------------------------------------------------------------ activar

    public bool Enabled
    {
        get => S.Enabled;
        set
        {
            if (S.Enabled == value)
                return;

            S.Enabled = value;
            Commit();
            ChangeLog.Info(T(value ? "Log.OverlayOn" : "Log.OverlayOff"));
            OnPropertyChanged(nameof(Enabled));
            OnPropertyChanged(nameof(EnabledText));
        }
    }

    public string EnabledText => T(S.Enabled ? "Ovl.On" : "Ovl.Off");
    public string HotkeyHint => S.Hotkey == "None" ? string.Empty : T("Ovl.Hotkey.Hint", S.Hotkey.Replace("+", " + "));
    public bool HasHotkey => S.Hotkey != "None";

    // ------------------------------------------------------------------ qué mostrar

    public bool Fps { get => S.Fps; set => Set(() => S.Fps = value, nameof(Fps)); }
    public bool OnePercentLow { get => S.OnePercentLow; set => Set(() => S.OnePercentLow = value, nameof(OnePercentLow)); }
    public bool FrameTime { get => S.FrameTime; set => Set(() => S.FrameTime = value, nameof(FrameTime)); }
    public bool CpuLoad { get => S.CpuLoad; set => Set(() => S.CpuLoad = value, nameof(CpuLoad)); }
    public bool CpuTemp { get => S.CpuTemp; set => Set(() => S.CpuTemp = value, nameof(CpuTemp)); }
    public bool CpuClock { get => S.CpuClock; set => Set(() => S.CpuClock = value, nameof(CpuClock)); }
    public bool CpuPower { get => S.CpuPower; set => Set(() => S.CpuPower = value, nameof(CpuPower)); }
    public bool GpuLoad { get => S.GpuLoad; set => Set(() => S.GpuLoad = value, nameof(GpuLoad)); }
    public bool GpuTemp { get => S.GpuTemp; set => Set(() => S.GpuTemp = value, nameof(GpuTemp)); }
    public bool GpuClock { get => S.GpuClock; set => Set(() => S.GpuClock = value, nameof(GpuClock)); }
    public bool GpuMemClock { get => S.GpuMemClock; set => Set(() => S.GpuMemClock = value, nameof(GpuMemClock)); }
    public bool GpuPower { get => S.GpuPower; set => Set(() => S.GpuPower = value, nameof(GpuPower)); }
    public bool Vram { get => S.Vram; set => Set(() => S.Vram = value, nameof(Vram)); }
    public bool Ram { get => S.Ram; set => Set(() => S.Ram = value, nameof(Ram)); }
    public bool Ping { get => S.Ping; set => Set(() => S.Ping = value, nameof(Ping)); }

    /// <summary>La temperatura del procesador necesita el controlador de sensores (PawnIO): se avisa para que no parezca un fallo del overlay.</summary>
    public bool CpuTempHint => S.CpuTemp && !HardwareSensors.PawnIoInstalled;

    private void Preset(bool fpsOnly)
    {
        var s = S;
        s.Fps = true;
        s.OnePercentLow = !fpsOnly;
        s.FrameTime = false;
        s.CpuLoad = s.CpuTemp = s.CpuClock = s.GpuLoad = s.GpuTemp = s.GpuClock = s.Vram = s.Ram = !fpsOnly;
        s.CpuPower = s.GpuMemClock = s.GpuPower = s.Ping = false;
        RefreshAll();
    }

    private void PresetFull()
    {
        var s = S;
        s.Fps = s.OnePercentLow = s.FrameTime = true;
        s.CpuLoad = s.CpuTemp = s.CpuClock = s.CpuPower = true;
        s.GpuLoad = s.GpuTemp = s.GpuClock = s.GpuMemClock = s.GpuPower = true;
        s.Vram = s.Ram = s.Ping = true;
        RefreshAll();
    }

    // ------------------------------------------------------------------ dónde y cómo

    public OverlayChoice? SelectedCorner
    {
        get => Corners.FirstOrDefault(c => c.Key == S.Corner);
        set
        {
            if (value is null || S.Corner == value.Key)
                return;

            S.Corner = value.Key;
            Commit();
            OnPropertyChanged(nameof(SelectedCorner));
        }
    }

    public OverlayChoice? SelectedLayout
    {
        get => Layouts.FirstOrDefault(c => c.Key == S.Layout);
        set
        {
            if (value is null || S.Layout == value.Key)
                return;

            S.Layout = value.Key;
            Commit();
            OnPropertyChanged(nameof(SelectedLayout));
        }
    }

    public OverlayChoice? SelectedWhen
    {
        get => Whens.FirstOrDefault(c => c.Key == S.When);
        set
        {
            if (value is null || S.When == value.Key)
                return;

            S.When = value.Key;
            Commit();
            OnPropertyChanged(nameof(SelectedWhen));
            OnPropertyChanged(nameof(WhenHint));
        }
    }

    public OverlayChoice? SelectedHotkey
    {
        get => Hotkeys.FirstOrDefault(c => c.Key == S.Hotkey);
        set
        {
            if (value is null || S.Hotkey == value.Key)
                return;

            S.Hotkey = value.Key;
            Commit();
            OnPropertyChanged(nameof(SelectedHotkey));
            OnPropertyChanged(nameof(HotkeyHint));
            OnPropertyChanged(nameof(HasHotkey));
        }
    }

    public string WhenHint => T(S.When == "Always" ? "Ovl.When.AlwaysHint" : "Ovl.When.GamesHint");

    public double Scale
    {
        get => S.ScalePercent;
        set
        {
            var clamped = (int)Math.Clamp(Math.Round(value), 60, 200);
            if (S.ScalePercent == clamped)
                return;

            S.ScalePercent = clamped;
            OnPropertyChanged(nameof(Scale));
            OnPropertyChanged(nameof(ScaleText));
            Schedule();
        }
    }

    public double Opacity
    {
        get => S.OpacityPercent;
        set
        {
            var clamped = (int)Math.Clamp(Math.Round(value), 30, 100);
            if (S.OpacityPercent == clamped)
                return;

            S.OpacityPercent = clamped;
            OnPropertyChanged(nameof(Opacity));
            OnPropertyChanged(nameof(OpacityText));
            Schedule();
        }
    }

    public string ScaleText => $"{S.ScalePercent} %";
    public string OpacityText => $"{S.OpacityPercent} %";

    public bool IsMoveMode => Model.IsMoveMode;
    public string MoveText => T(Model.IsMoveMode ? "Ovl.MoveDone" : "Ovl.Move");
    public string PositionText => S.Corner == "Custom" ? T("Ovl.Position.Custom") : string.Empty;

    private void ToggleMove()
    {
        if (!S.Enabled && !Model.IsMoveMode)
        {
            // Para colocarlo hay que verlo: se enciende.
            S.Enabled = true;
            Commit();
            OnPropertyChanged(nameof(Enabled));
        }

        _service.SetMoveMode(!Model.IsMoveMode);
        OnPropertyChanged(nameof(IsMoveMode));
        OnPropertyChanged(nameof(MoveText));
        OnPropertyChanged(nameof(SelectedCorner));
        OnPropertyChanged(nameof(PositionText));
    }

    // ------------------------------------------------------------------ contador de FPS

    public bool FpsInstalled => FrameMonitor.IsInstalled;
    public bool FpsNotInstalled => !FrameMonitor.IsInstalled;
    public bool NeedsFps => S.Fps || S.OnePercentLow || S.FrameTime;
    public bool FpsAdminNeeded => _service.FpsState == "AccessDenied";
    public bool FpsWorking => _service.FpsState == "Ready";
    public bool IsInstalling => _installing;

    public string FpsStateText => _installing ? _installText : _service.FpsState switch
    {
        "Ready" => T("Ovl.Fps.Ready"),
        "Waiting" => T("Ovl.Fps.Waiting"),
        "AccessDenied" => T("Ovl.Fps.AccessDenied"),
        "Failed" => T("Ovl.Fps.Failed", _service.FpsDetail),
        _ => FrameMonitor.IsInstalled ? T("Ovl.Fps.Waiting") : T("Ovl.Fps.NotInstalled"),
    };

    private async Task InstallAsync()
    {
        _installing = true;
        _installText = T("Ovl.Fps.Installing");
        RefreshStatus();
        try
        {
            var progress = new Progress<string>(step =>
            {
                _installText = T(step == "verify" ? "Ovl.Fps.Verifying" : "Ovl.Fps.Installing");
                OnPropertyChanged(nameof(FpsStateText));
            });

            var result = await FrameMonitor.InstallAsync(progress, CancellationToken.None);
            if (result.Success)
            {
                ChangeLog.Info(T("Log.PresentMonInstalled"));
                _service.RefreshFrameComponent();
            }
            else
            {
                _installText = result.Message.StartsWith("signature", StringComparison.Ordinal)
                    ? T("Ovl.Fps.Signature")
                    : T("Ovl.Fps.InstallFailed", result.Message);
                ChangeLog.Warning(_installText);
                await Task.Delay(100);
            }
        }
        finally
        {
            var failed = !FrameMonitor.IsInstalled;
            _installing = false;
            if (!failed)
                _installText = string.Empty;

            RefreshStatus(keepInstallText: failed);
        }
    }

    private void Remove()
    {
        _service.RefreshFrameComponent();
        FrameMonitor.Uninstall();
        _service.RefreshFrameComponent();
        RefreshStatus();
    }

    // ------------------------------------------------------------------ plumbing

    private void Set(Action change, string property)
    {
        change();
        OnPropertyChanged(property);
        OnPropertyChanged(nameof(CpuTempHint));
        OnPropertyChanged(nameof(NeedsFps));
        Commit();
    }

    private void Schedule()
    {
        _debounce.Stop();
        _debounce.Start();
    }

    private void Commit()
    {
        SettingsService.Save();
        _service.Apply();
        RefreshStatus();
    }

    private void RefreshAll()
    {
        Commit();
        OnPropertyChanged(string.Empty);
    }

    private void RefreshStatus(bool keepInstallText = false)
    {
        if (!keepInstallText && !_installing)
            _installText = string.Empty;

        OnPropertyChanged(nameof(FpsInstalled));
        OnPropertyChanged(nameof(FpsNotInstalled));
        OnPropertyChanged(nameof(NeedsFps));
        OnPropertyChanged(nameof(FpsAdminNeeded));
        OnPropertyChanged(nameof(FpsWorking));
        OnPropertyChanged(nameof(IsInstalling));
        OnPropertyChanged(nameof(FpsStateText));
        OnPropertyChanged(nameof(IsMoveMode));
        OnPropertyChanged(nameof(MoveText));
        OnPropertyChanged(nameof(SelectedCorner));
        OnPropertyChanged(nameof(PositionText));
        InstallCommand.NotifyCanExecuteChanged();
        RemoveCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Mientras la pantalla está a la vista se lee en directo para la vista previa, aunque el overlay esté apagado.</summary>
    public void SetActive(bool active)
    {
        if (!active && Model.IsMoveMode)
        {
            _service.SetMoveMode(false);
            OnPropertyChanged(nameof(IsMoveMode));
            OnPropertyChanged(nameof(MoveText));
        }

        _service.SetPreview(active);
    }
}
