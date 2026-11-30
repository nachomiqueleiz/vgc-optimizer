using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.Input;
using WinForge.Core.Common;
using WinForge.Core.GameMode;
using WinForge.Core.Platform;
using WinForge.Services;

namespace WinForge.ViewModels;

public sealed class GameItem : LocalizedObject
{
    private bool _expanded;
    private string _optionError = string.Empty;

    public GameItem(string name, Action<GameItem> remove)
    {
        Name = name;
        RemoveCommand = new RelayCommand(() => remove(this));
        ToggleOptionsCommand = new RelayCommand(() =>
        {
            Expanded = !Expanded;
            Refresh();
        });
    }

    public string Name { get; }
    public RelayCommand RemoveCommand { get; }
    public RelayCommand ToggleOptionsCommand { get; }

    public bool Expanded { get => _expanded; private set => SetProperty(ref _expanded, value); }

    private static GameModeSettings Settings => SettingsService.Current.GameMode;

    /// <summary>Ruta del .exe si ya se conoce (se aprende al ver el juego ejecutarse o al buscarlo en las tiendas).</summary>
    public string? ExePath => Settings.GamePaths.FirstOrDefault(p => p.Key.Equals(Name, StringComparison.OrdinalIgnoreCase)).Value;

    public bool HasPath => !string.IsNullOrEmpty(ExePath);

    public string PlaytimeText
    {
        get
        {
            var entry = Settings.Playtime.FirstOrDefault(p => p.Key.Equals(Name, StringComparison.OrdinalIgnoreCase)).Value;
            if (entry is null || entry.Seconds < 60)
                return T("Game.Playtime.None");

            var span = TimeSpan.FromSeconds(entry.Seconds);
            var time = span.TotalHours >= 1 ? T("Game.Playtime.Hours", (int)span.TotalHours, span.Minutes) : T("Game.Playtime.Minutes", (int)span.TotalMinutes);
            return T("Game.Playtime.Total", time, entry.Sessions, entry.LastPlayed.ToString("dd/MM/yyyy"));
        }
    }

    // ------------------------------------------------- ajustes de este juego (leídos del registro)

    public string OptionError { get => _optionError; private set { if (SetProperty(ref _optionError, value)) OnPropertyChanged(nameof(HasOptionError)); } }
    public bool HasOptionError => _optionError.Length > 0;

    public bool CpuHigh { get => Safe(() => GameOptions.IsCpuHigh(Name)); set => Apply(() => GameOptions.SetCpuHigh(Name, value)); }
    public bool IoHigh { get => Safe(() => GameOptions.IsIoHigh(Name)); set => Apply(() => GameOptions.SetIoHigh(Name, value)); }
    public bool GpuHigh { get => HasPath && Safe(() => GameOptions.IsGpuHigh(ExePath!)); set => Apply(() => GameOptions.SetGpuHigh(ExePath!, value)); }
    public bool FsoOff { get => HasPath && Safe(() => GameOptions.IsFsoOff(ExePath!)); set => Apply(() => GameOptions.SetFsoOff(ExePath!, value)); }

    private static bool Safe(Func<bool> read)
    {
        try
        {
            return read();
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    private void Apply(Action change)
    {
        try
        {
            change();
            OptionError = string.Empty;
            ChangeLog.Info(T("Log.GameOption", Name));
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            OptionError = T("Game.Option.Denied");
        }

        Refresh();
    }

    public void Refresh() => OnPropertyChanged(string.Empty);
}

/// <summary>Un juego encontrado en las tiendas, con casilla para elegirlo.</summary>
public sealed class FoundGame : LocalizedObject
{
    private bool _isChecked;

    public FoundGame(InstalledGame game, bool alreadyAdded)
    {
        Game = game;
        AlreadyAdded = alreadyAdded;
        _isChecked = !alreadyAdded;
    }

    public InstalledGame Game { get; }
    public bool AlreadyAdded { get; }
    public bool IsChecked { get => _isChecked; set => SetProperty(ref _isChecked, value); }
    public string Title => Game.Title;
    public string Detail => AlreadyAdded ? T("Game.Scan.Added", Game.Store, Game.ProcessName) : $"{Game.Store}  ·  {Game.ProcessName}.exe";
}

/// <summary>Vista "Modo Juego": lista de juegos, opciones y estado en vivo.</summary>
public sealed class GameModeViewModel : LocalizedObject
{
    /// <summary>Nombres de proceso de juegos populares para añadir con un clic.</summary>
    public static IReadOnlyList<string> Popular { get; } = new[]
    {
        "cs2", "VALORANT-Win64-Shipping", "FortniteClient-Win64-Shipping", "r5apex", "r5apex_dx12", "Overwatch", "dota2",
        "GTA5", "RocketLeague", "eldenring", "RainbowSix", "RainbowSix_Vulkan", "cod", "Cyberpunk2077", "RobloxPlayerBeta",
        "Minecraft.Windows", "bf2042", "TslGame", "RustClient", "Marvel-Win64-Shipping", "League of Legends", "HogwartsLegacy",
    };

    private readonly GameModeService _service;
    private string _newGameName = string.Empty;
    private string? _selectedPopular;
    private string? _selectedRunning;
    private bool _loadingRunning;

    public GameModeViewModel(GameModeService service)
    {
        _service = service;
        _service.StateChanged += () => Application.Current.Dispatcher.InvokeAsync(() =>
        {
            OnPropertyChanged(string.Empty);
            foreach (var game in Games)
                game.Refresh(); // tiempo jugado y ruta aprendida
        });

        foreach (var game in Settings.Games)
            Games.Add(new GameItem(game, RemoveGame));

        AddGameCommand = new RelayCommand(() => AddGame(NewGameName), () => !string.IsNullOrWhiteSpace(NewGameName));
        AddPopularCommand = new RelayCommand(() => AddGame(SelectedPopular), () => SelectedPopular is not null);
        AddRunningCommand = new RelayCommand(() => AddGame(SelectedRunning), () => SelectedRunning is not null);
        RefreshRunningCommand = new AsyncRelayCommand(LoadRunningAsync);
        ScanStoresCommand = new AsyncRelayCommand(ScanStoresAsync, () => !_scanning);
        AddFoundCommand = new RelayCommand(AddFound, () => Found.Any(f => f.IsChecked && !f.AlreadyAdded));
    }

    // ------------------------------------------------------------ buscar en las tiendas

    private bool _scanning;
    private string _scanStatus = string.Empty;

    public ObservableCollection<FoundGame> Found { get; } = new();
    public AsyncRelayCommand ScanStoresCommand { get; }
    public RelayCommand AddFoundCommand { get; }
    public bool Scanning { get => _scanning; private set { if (SetProperty(ref _scanning, value)) ScanStoresCommand.NotifyCanExecuteChanged(); } }
    public string ScanStatus { get => _scanStatus; private set => SetProperty(ref _scanStatus, value); }
    public bool HasFound => Found.Count > 0;

    private async Task ScanStoresAsync()
    {
        Scanning = true;
        ScanStatus = T("Game.Scan.Running");
        try
        {
            var games = await Task.Run(GameLibraryScanner.Scan);
            Found.Clear();
            foreach (var game in games)
            {
                var added = Settings.Games.Any(g => g.Equals(game.ProcessName, StringComparison.OrdinalIgnoreCase));
                var row = new FoundGame(game, added);
                row.PropertyChanged += (_, _) => AddFoundCommand.NotifyCanExecuteChanged();
                Found.Add(row);
            }

            ScanStatus = games.Count == 0 ? T("Game.Scan.None") : T("Game.Scan.Found", games.Count);
            AddFoundCommand.NotifyCanExecuteChanged();
            OnPropertyChanged(nameof(HasFound));
        }
        catch (Exception ex)
        {
            ScanStatus = ex.Message;
        }
        finally
        {
            Scanning = false;
        }
    }

    private void AddFound()
    {
        var chosen = Found.Where(f => f.IsChecked && !f.AlreadyAdded).ToList();
        foreach (var found in chosen)
        {
            AddGame(found.Game.ProcessName);
            if (found.Game.ExePath.Length > 0)
                Settings.GamePaths[ProcessControl.NormalizeName(found.Game.ProcessName)] = found.Game.ExePath;
        }

        Persist();
        ScanStatus = T("Game.Scan.AddedCount", chosen.Count);
        Found.Clear();
        OnPropertyChanged(nameof(HasFound));
        AddFoundCommand.NotifyCanExecuteChanged();
    }

    private static GameModeSettings Settings => SettingsService.Current.GameMode;

    public ObservableCollection<GameItem> Games { get; } = new();
    public ObservableCollection<string> Running { get; } = new();

    public RelayCommand AddGameCommand { get; }
    public RelayCommand AddPopularCommand { get; }
    public RelayCommand AddRunningCommand { get; }
    public AsyncRelayCommand RefreshRunningCommand { get; }

    // --------------------------------------------------------------- estado

    public bool Enabled
    {
        get => Settings.Enabled;
        set
        {
            if (Settings.Enabled == value)
                return;

            Settings.Enabled = value;
            Persist();
            OnPropertyChanged(string.Empty);
        }
    }

    public bool IsActive => _service.IsActive;

    public string StatusTitle => !Enabled
        ? T("Game.Status.Off")
        : IsActive ? T("Game.Status.Active", _service.ActiveGame ?? string.Empty)
        : Games.Count == 0 ? T("Game.Status.NoGames")
        : T("Game.Status.Waiting", Games.Count);

    public string StatusDetail => !Enabled
        ? T("Game.Status.OffDetail")
        : IsActive ? T("Game.Status.ActiveDetail")
        : T("Game.Status.WaitingDetail");

    // ----------------------------------------------------------- lista de juegos

    public string NewGameName
    {
        get => _newGameName;
        set
        {
            if (SetProperty(ref _newGameName, value))
                AddGameCommand.NotifyCanExecuteChanged();
        }
    }

    public string? SelectedPopular
    {
        get => _selectedPopular;
        set
        {
            if (SetProperty(ref _selectedPopular, value))
                AddPopularCommand.NotifyCanExecuteChanged();
        }
    }

    public string? SelectedRunning
    {
        get => _selectedRunning;
        set
        {
            if (SetProperty(ref _selectedRunning, value))
                AddRunningCommand.NotifyCanExecuteChanged();
        }
    }

    private void AddGame(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return;

        var name = ProcessControl.NormalizeName(raw);
        if (Settings.Games.Any(g => g.Equals(name, StringComparison.OrdinalIgnoreCase)))
            return;

        Settings.Games.Add(name);
        Games.Add(new GameItem(name, RemoveGame));
        NewGameName = string.Empty;
        Persist();
        OnPropertyChanged(nameof(StatusTitle));
    }

    private void RemoveGame(GameItem item)
    {
        Settings.Games.RemoveAll(g => g.Equals(item.Name, StringComparison.OrdinalIgnoreCase));
        Games.Remove(item);
        Persist();
        OnPropertyChanged(nameof(StatusTitle));
    }

    /// <summary>Programas abiertos con ventana: la forma más fácil de añadir el juego que estás ejecutando.</summary>
    public async Task LoadRunningAsync()
    {
        if (_loadingRunning)
            return;

        _loadingRunning = true;
        try
        {
            var names = await Task.Run(() =>
            {
                var found = new SortedSet<string>(StringComparer.CurrentCultureIgnoreCase);
                foreach (var process in Process.GetProcesses())
                {
                    using (process)
                    {
                        try
                        {
                            if (process.MainWindowHandle != IntPtr.Zero && process.Id != Environment.ProcessId)
                                found.Add(process.ProcessName);
                        }
                        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                        {
                            // Proceso terminado mientras se leía.
                        }
                    }
                }

                return found.ToList();
            });

            Running.Clear();
            foreach (var name in names)
                Running.Add(name);
        }
        finally
        {
            _loadingRunning = false;
        }
    }

    // -------------------------------------------------------------- opciones

    public bool RaisePriority { get => Settings.RaisePriority; set => Set(v => Settings.RaisePriority = v, value); }
    public bool ReduceBackground { get => Settings.ReduceBackground; set => Set(v => Settings.ReduceBackground = v, value); }
    public bool PauseBackground { get => Settings.PauseBackground; set => Set(v => Settings.PauseBackground = v, value); }
    public bool CleanRam { get => Settings.CleanRam; set => Set(v => Settings.CleanRam = v, value); }
    public bool HoldTimer { get => Settings.HoldTimer; set => Set(v => Settings.HoldTimer = v, value); }
    public bool MaxPowerPlan { get => Settings.MaxPowerPlan; set => Set(v => Settings.MaxPowerPlan = v, value); }
    public bool PrioritizeAudio { get => Settings.PrioritizeAudio; set => Set(v => Settings.PrioritizeAudio = v, value); }
    public bool PauseServices { get => Settings.PauseServices; set => Set(v => Settings.PauseServices = v, value); }
    public string PausedServicesText => string.Join(", ", ServicePauser.Services);
    public bool SilenceNotifications { get => Settings.SilenceNotifications; set => Set(v => Settings.SilenceNotifications = v, value); }

    public string ReduceListText
    {
        get => string.Join(", ", Settings.ReduceList);
        set
        {
            Settings.ReduceList = Split(value);
            Persist();
        }
    }

    public string PauseListText
    {
        get => string.Join(", ", Settings.PauseList);
        set
        {
            Settings.PauseList = Split(value);
            Persist();
        }
    }

    private void Set(Action<bool> assign, bool value)
    {
        assign(value);
        Persist();
        OnPropertyChanged(string.Empty);
    }

    private static List<string> Split(string text) =>
        text.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(ProcessControl.NormalizeName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private void Persist()
    {
        SettingsService.Save();
        _service.Apply(Settings);
    }
}
