using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Reflection;
using System.Windows;
using CommunityToolkit.Mvvm.Input;
using WinForge.Core.Common;
using WinForge.Core.Memory;
using WinForge.Core.Platform;
using WinForge.Localization;
using WinForge.Services;

namespace WinForge.ViewModels;

/// <summary>Selector de idioma compartido por la barra lateral y la vista de Ajustes.</summary>
public sealed class LanguageSelector : LocalizedObject
{
    public IReadOnlyList<LanguageInfo> Languages => LocalizationManager.SupportedLanguages;

    public string SelectedCode
    {
        get => LocalizationManager.CurrentLanguage;
        set
        {
            if (!string.IsNullOrEmpty(value) && value != LocalizationManager.CurrentLanguage)
                LocalizationManager.SetLanguage(value);
        }
    }
}

/// <summary>Vista "Ajustes": idioma, comportamiento de la ventana y arranque, punto de restauración, permisos y registro.</summary>
public sealed class SettingsViewModel : LocalizedObject
{
    private bool _isCreatingRestorePoint;
    private string _restoreStatus = string.Empty;
    private bool _restoreFailed;
    private bool _startWithWindows;
    private bool _loadingAutoStart = true;
    private string _autoStartStatus = string.Empty;

    public SettingsViewModel(LanguageSelector language, UpdateViewModel update, OnboardingViewModel onboarding)
    {
        Language = language;
        Update = update;
        Onboarding = onboarding;
        RestartTourCommand = new RelayCommand(() => Onboarding.StartTour());
        RestartWelcomeCommand = new RelayCommand(() => Onboarding.Restart());

        foreach (var accent in Accents)
            accent.Select = new RelayCommand(() => SelectAccent(accent));

        CreateRestorePointCommand = new AsyncRelayCommand(CreateRestorePointAsync, () => !IsCreatingRestorePoint);
        ClearLogCommand = new RelayCommand(ChangeLog.Clear);
        OpenDataFolderCommand = new RelayCommand(OpenDataFolder);
        ExitCommand = new RelayCommand(() => ((App)Application.Current).ExitApp());
        RestartAsAdminCommand = new RelayCommand(() => ((App)Application.Current).RestartAsAdmin(), () => !IsElevated);

        // El estado real de la tarea programada se lee en segundo plano (lanza schtasks).
        _ = LoadAutoStartAsync();
    }

    public LanguageSelector Language { get; }
    public UpdateViewModel Update { get; }
    public OnboardingViewModel Onboarding { get; }
    public RelayCommand RestartTourCommand { get; }
    public RelayCommand RestartWelcomeCommand { get; }

    public bool ShowTips
    {
        get => SettingsService.Current.General.ShowTips;
        set
        {
            SettingsService.Current.General.ShowTips = value;
            SettingsService.Save();
            OnPropertyChanged(nameof(ShowTips));
            Onboarding.RefreshTipVisibility();
        }
    }

    public AsyncRelayCommand CreateRestorePointCommand { get; }
    public RelayCommand ClearLogCommand { get; }
    public RelayCommand OpenDataFolderCommand { get; }
    public RelayCommand ExitCommand { get; }
    public RelayCommand RestartAsAdminCommand { get; }

    public ObservableCollection<LogEntry> LogEntries => ChangeLog.Entries;

    public bool IsElevated => SystemMetrics.IsElevated;
    public bool PrivilegesGranted => MemoryCleaner.PrivilegeStatus.AllGranted;

    public string VersionText =>
        $"{T("App.Version")} {Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.0.0"}";

    public string DataFolder => SettingsService.DataDirectory;

    /// <summary>Colores de acento para elegir (se aplica al instante en toda la app).</summary>
    public IReadOnlyList<AccentOption> Accents { get; } = AccentTheme.Presets.Select(p => new AccentOption(p)).ToList();

    public void SelectAccent(AccentOption option)
    {
        SettingsService.Current.General.Accent = option.Preset.Key;
        SettingsService.Save();
        AccentTheme.Apply(option.Preset.Key);
        foreach (var other in Accents)
            other.Refresh();
    }

    /// <summary>Menú compacto (secciones con pestañas) o clásico (lista completa). Se aplica al instante.</summary>
    public bool CompactMenu => UiPreferences.Instance.CompactMenu;

    public RelayCommand UseCompactMenuCommand => _useCompact ??= new RelayCommand(() => SetMenu(true));
    public RelayCommand UseClassicMenuCommand => _useClassic ??= new RelayCommand(() => SetMenu(false));
    private RelayCommand? _useCompact, _useClassic;

    private void SetMenu(bool compact)
    {
        UiPreferences.Instance.CompactMenu = compact;
        OnPropertyChanged(nameof(CompactMenu));
    }

    /// <summary>Mostrar los cuadros de ayuda de cada pantalla (se aplica al instante en toda la app).</summary>
    public bool ShowHelp
    {
        get => UiPreferences.Instance.ShowHelp;
        set
        {
            UiPreferences.Instance.ShowHelp = value;
            OnPropertyChanged(nameof(ShowHelp));
        }
    }

    // ------------------------------------------------------ ventana y segundo plano

    public bool CloseToTray
    {
        get => SettingsService.Current.General.CloseToTray;
        set
        {
            SettingsService.Current.General.CloseToTray = value;
            SettingsService.Save();
            OnPropertyChanged(nameof(CloseToTray));
        }
    }

    public bool MinimizeToTray
    {
        get => SettingsService.Current.General.MinimizeToTray;
        set
        {
            SettingsService.Current.General.MinimizeToTray = value;
            SettingsService.Save();
            OnPropertyChanged(nameof(MinimizeToTray));
        }
    }

    /// <summary>Abrir siempre como administrador. Se aplica en el próximo inicio (la marca del .exe se cambia al momento).</summary>
    public bool AlwaysRunAsAdmin
    {
        get => SettingsService.Current.General.AlwaysRunAsAdmin;
        set
        {
            SettingsService.Current.General.AlwaysRunAsAdmin = value;
            SettingsService.Save();
            AdminLaunch.Apply(value);
            OnPropertyChanged(nameof(AlwaysRunAsAdmin));
        }
    }

    /// <summary>Iniciar con Windows, directamente en la bandeja (tarea programada elevada, sin pedir UAC en cada inicio).</summary>
    public bool StartWithWindows
    {
        get => _startWithWindows;
        set
        {
            if (_startWithWindows == value || _loadingAutoStart)
                return;

            _ = SetAutoStartAsync(value);
        }
    }

    public string AutoStartStatus { get => _autoStartStatus; private set => SetProperty(ref _autoStartStatus, value); }

    private async Task LoadAutoStartAsync()
    {
        try
        {
            _startWithWindows = await Task.Run(AutoStart.IsEnabled);
        }
        catch (Exception)
        {
            _startWithWindows = false;
        }

        _loadingAutoStart = false;
        OnPropertyChanged(nameof(StartWithWindows));
    }

    private async Task SetAutoStartAsync(bool enable)
    {
        _loadingAutoStart = true;
        try
        {
            await Task.Run(() =>
            {
                if (enable)
                    AutoStart.Enable();
                else
                    AutoStart.Disable();
            });

            _startWithWindows = enable;
            AutoStartStatus = string.Empty;
            ChangeLog.Info(T(enable ? "Log.AutoStartOn" : "Log.AutoStartOff"));
        }
        catch (Exception ex)
        {
            AutoStartStatus = $"{T("Settings.AutoStartFailed")} {ex.Message}";
            ChangeLog.Error(AutoStartStatus);
        }
        finally
        {
            _loadingAutoStart = false;
            OnPropertyChanged(nameof(StartWithWindows));
        }
    }

    // --------------------------------------------------------- punto de restauración

    public bool IsCreatingRestorePoint
    {
        get => _isCreatingRestorePoint;
        private set
        {
            if (SetProperty(ref _isCreatingRestorePoint, value))
                CreateRestorePointCommand.NotifyCanExecuteChanged();
        }
    }

    public string RestoreStatus
    {
        get => _restoreStatus;
        private set => SetProperty(ref _restoreStatus, value);
    }

    public bool RestoreFailed
    {
        get => _restoreFailed;
        private set => SetProperty(ref _restoreFailed, value);
    }

    private async Task CreateRestorePointAsync()
    {
        IsCreatingRestorePoint = true;
        RestoreFailed = false;
        RestoreStatus = T("Settings.Restore.Creating");

        try
        {
            var description = $"VGC Optimizer {DateTime.Now:yyyy-MM-dd HH:mm}";
            var outcome = await RestorePointService.CreateAsync(description);

            if (outcome.Success)
            {
                RestoreStatus = T("Settings.Restore.Success");
                ChangeLog.Info(T("Log.RestorePointOk", description));
            }
            else
            {
                RestoreFailed = true;
                RestoreStatus = $"{T("Settings.Restore.Failed")} {outcome.Message}";
                ChangeLog.Error(T("Log.RestorePointFailed", outcome.Message));
            }
        }
        finally
        {
            IsCreatingRestorePoint = false;
        }
    }

    private void OpenDataFolder()
    {
        try
        {
            System.IO.Directory.CreateDirectory(SettingsService.DataDirectory);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{SettingsService.DataDirectory}\"") { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or System.IO.IOException)
        {
            ChangeLog.Warning(ex.Message);
        }
    }
}

/// <summary>Un color de acento en la lista de Ajustes (círculo de color + marca si es el elegido).</summary>
public sealed class AccentOption : LocalizedObject
{
    public AccentOption(AccentPreset preset)
    {
        Preset = preset;
        Brush = new System.Windows.Media.SolidColorBrush(preset.Accent);
        Brush.Freeze();
    }

    public AccentPreset Preset { get; }
    public System.Windows.Media.Brush Brush { get; }
    public RelayCommand Select { get; set; } = null!;
    public string Name => T($"Settings.Accent.{Preset.Key}");
    public bool IsSelected => AccentTheme.Find(SettingsService.Current.General.Accent).Key == Preset.Key;
    public void Refresh() => OnPropertyChanged(nameof(IsSelected));
}