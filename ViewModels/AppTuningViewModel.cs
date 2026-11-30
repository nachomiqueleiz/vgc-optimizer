using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.Input;
using WinForge.Core.AppTuning;
using WinForge.Core.Common;
using WinForge.Services;
using WinForge.Views;

namespace WinForge.ViewModels;

/// <summary>Una instalación de Discord con sus ajustes y su estado de Vencord.</summary>
public sealed class DiscordRow : LocalizedObject
{
    private readonly AppTuningViewModel _owner;

    public DiscordRow(DiscordInstall install, AppTuningViewModel owner)
    {
        Install = install;
        _owner = owner;
        RestoreHwCommand = new AsyncRelayCommand(() => _owner.RestoreHwAsync(this), () => !_owner.IsBusy && DiscordService.HasOriginal(Install));
        InstallVencordCommand = new AsyncRelayCommand(() => _owner.VencordAsync(this, "install"), () => !_owner.IsBusy);
        RepairVencordCommand = new AsyncRelayCommand(() => _owner.VencordAsync(this, "repair"), () => !_owner.IsBusy);
        UninstallVencordCommand = new AsyncRelayCommand(() => _owner.VencordAsync(this, "uninstall"), () => !_owner.IsBusy);
    }

    public DiscordInstall Install { get; }
    public AsyncRelayCommand RestoreHwCommand { get; }
    public AsyncRelayCommand InstallVencordCommand { get; }
    public AsyncRelayCommand RepairVencordCommand { get; }
    public AsyncRelayCommand UninstallVencordCommand { get; }

    public string Name => T($"Tune.Discord.{Install.Branch}");
    public string VersionText => T("Tune.Discord.Version", Install.AppFolderName.Replace("app-", string.Empty));
    public string RunningText => DiscordService.IsRunning(Install) ? T("Tune.Discord.Running") : T("Tune.Discord.Closed");

    // ------------------------------------------------------------- aceleración por hardware

    /// <summary>true = la aceleración por hardware de Discord está desactivada (la casilla del interruptor).</summary>
    public bool HwDisabled
    {
        get => !DiscordService.ReadHardwareAcceleration(Install);
        set
        {
            if (value == HwDisabled || _owner.IsBusy)
                return;

            _ = _owner.SetHwAsync(this, disable: value);
        }
    }

    public bool CanRestoreHw => DiscordService.HasOriginal(Install);

    // ------------------------------------------------------------------ Vencord

    public bool IsPatched => Install.IsPatched;

    /// <summary>La instaló esta app y ya no está: una actualización de Discord la desactiva.</summary>
    public bool NeedsRepair => !IsPatched && SettingsService.Current.AppTuning.VencordBranches.Contains(Install.Branch);

    /// <summary>Vencord está puesto, pero no es el que trae esta versión de la app (falta el plugin de pantalla completa): «Reparar» lo actualiza.</summary>
    public bool NeedsBundleUpdate => IsPatched && DiscordService.HasBundle && !DiscordService.BundleCurrent;

    public string VencordState => IsPatched
        ? (NeedsBundleUpdate ? T("Tune.Vencord.Outdated") : T("Tune.Vencord.On"))
        : NeedsRepair ? T("Tune.Vencord.Lost") : T("Tune.Vencord.Off");
    public bool CanInstallVencord => !IsPatched && !NeedsRepair;
    public bool CanRepairVencord => IsPatched || NeedsRepair;

    public void Refresh()
    {
        OnPropertyChanged(string.Empty);
        RestoreHwCommand.NotifyCanExecuteChanged();
        InstallVencordCommand.NotifyCanExecuteChanged();
        RepairVencordCommand.NotifyCanExecuteChanged();
        UninstallVencordCommand.NotifyCanExecuteChanged();
    }
}

/// <summary>Una opción de rendimiento de un navegador (interruptor que lee el estado real del registro).</summary>
public sealed class BrowserOptionRow : LocalizedObject
{
    private readonly AppTuningViewModel _owner;
    private string _error = string.Empty;

    public BrowserOptionRow(BrowserOption option, AppTuningViewModel owner)
    {
        Option = option;
        _owner = owner;
    }

    public BrowserOption Option { get; }
    public string Title => T($"Tune.Browser.{Option.Id}.Title");
    public string Description => T($"Tune.Browser.{Option.Id}.Desc");

    public bool IsOn
    {
        get
        {
            try
            {
                return Option.Tweak.IsActive();
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException)
            {
                return false;
            }
        }
        set
        {
            if (value == IsOn || _owner.IsBusy)
                return;

            _ = _owner.ToggleBrowserOptionAsync(this, value);
        }
    }

    public string Error { get => _error; set { if (SetProperty(ref _error, value)) OnPropertyChanged(nameof(HasError)); } }
    public bool HasError => _error.Length > 0;
    public void Refresh() => OnPropertyChanged(nameof(IsOn));
}

/// <summary>Un navegador instalado con sus opciones.</summary>
public sealed class BrowserCard : LocalizedObject
{
    public BrowserCard(BrowserInfo browser, AppTuningViewModel owner)
    {
        Browser = browser;
        Options = BrowserTuning.OptionsFor(browser).Select(o => new BrowserOptionRow(o, owner)).ToList();
    }

    public BrowserInfo Browser { get; }
    public IReadOnlyList<BrowserOptionRow> Options { get; }
    public string Name => Browser.Name;
}

/// <summary>Vista «Optimizar apps»: ajustes de rendimiento de programas de terceros (Discord…) y Vencord, siempre con copia y reversibles.</summary>
public sealed class AppTuningViewModel : LocalizedObject, IActivatable
{
    private bool _busy;
    private string _busyText = string.Empty;
    private string _status = string.Empty;
    private bool _loaded;

    public AppTuningViewModel()
    {
        RefreshCommand = new RelayCommand(Reload, () => !IsBusy);
    }

    public ObservableCollection<DiscordRow> Discords { get; } = new();
    public ObservableCollection<BrowserCard> Browsers { get; } = new();
    public bool HasBrowsers => Browsers.Count > 0;

    // ------------------------------------------------------------------ Steam

    public bool HasSteam => SteamTuning.ExePath() is not null;

    /// <summary>true = Steam arranca con Windows (el interruptor muestra el estado real del registro).</summary>
    public bool SteamAutostart
    {
        get => SteamTuning.IsAutostart();
        set
        {
            if (value == SteamTuning.IsAutostart())
                return;

            try
            {
                SteamTuning.SetAutostart(value);
                Status = T(value ? "Tune.Steam.On" : "Tune.Steam.Off");
                ChangeLog.Info(T("Log.SteamAutostart", value ? "on" : "off"));
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException)
            {
                Status = T("Tune.Failed", ex.Message);
            }

            OnPropertyChanged(nameof(SteamAutostart));
            OnPropertyChanged(nameof(SteamCanRestore));
        }
    }

    public bool SteamCanRestore => SteamTuning.CanRestore;

    public async Task ToggleBrowserOptionAsync(BrowserOptionRow row, bool on)
    {
        IsBusy = true;
        BusyText = T("Tune.Busy.Browser");
        try
        {
            await Task.Run(() =>
            {
                if (on)
                    row.Option.Tweak.Apply();
                else
                    row.Option.Tweak.Revert();
            });

            row.Error = string.Empty;
            Status = T(on ? "Tune.Browser.Applied" : "Tune.Browser.Reverted", row.Option.Browser.Name);
            ChangeLog.Info(T("Log.BrowserOption", row.Option.Browser.Name, row.Option.Id, on ? "on" : "off"));
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException)
        {
            row.Error = T("Tune.Browser.Denied");
        }
        catch (Exception ex)
        {
            row.Error = ex.Message;
        }
        finally
        {
            IsBusy = false;
            row.Refresh();
        }
    }
    public RelayCommand RefreshCommand { get; }
    public bool HasDiscord => Discords.Count > 0;
    public bool NoDiscord => _loaded && Discords.Count == 0;
    public bool NoApps => _loaded && Discords.Count == 0 && Browsers.Count == 0 && !HasSteam;

    public bool IsBusy
    {
        get => _busy;
        private set
        {
            if (SetProperty(ref _busy, value))
            {
                RefreshCommand.NotifyCanExecuteChanged();
                foreach (var row in Discords)
                    row.Refresh();
            }
        }
    }

    public string BusyText { get => _busyText; private set => SetProperty(ref _busyText, value); }
    public string Status { get => _status; private set => SetProperty(ref _status, value); }

    /// <summary>Cada vez que se entra en la pantalla se vuelve a mirar (Discord pudo actualizarse o cerrarse).</summary>
    public void SetActive(bool active)
    {
        if (active && !IsBusy)
            Reload();
    }

    public void Reload()
    {
        var found = DiscordService.Find();
        Discords.Clear();
        foreach (var install in found)
            Discords.Add(new DiscordRow(install, this));

        Browsers.Clear();
        foreach (var browser in BrowserTuning.Find())
            Browsers.Add(new BrowserCard(browser, this));

        _loaded = true;
        OnPropertyChanged(nameof(HasBrowsers));
        OnPropertyChanged(nameof(HasSteam));
        OnPropertyChanged(nameof(SteamAutostart));
        OnPropertyChanged(nameof(SteamCanRestore));
        OnPropertyChanged(nameof(NoApps));
        OnPropertyChanged(nameof(HasDiscord));
        OnPropertyChanged(nameof(NoDiscord));
    }

    // ------------------------------------------------------------ aceleración por hardware

    public async Task SetHwAsync(DiscordRow row, bool disable)
    {
        var running = DiscordService.IsRunning(row.Install);
        if (running && Dialogs.Show(T("Tune.Discord.CloseConfirm"), row.Name, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            row.Refresh();
            return;
        }

        IsBusy = true;
        BusyText = T("Tune.Busy.Hw");
        try
        {
            if (running)
                await DiscordService.CloseAsync(row.Install);

            await Task.Run(() => DiscordService.SetHardwareAcceleration(row.Install, enabled: !disable));
            if (running)
                DiscordService.Start(row.Install);

            Status = T(disable ? "Tune.Hw.Disabled" : "Tune.Hw.Enabled", row.Name);
            ChangeLog.Info(T("Log.DiscordHw", row.Name, disable ? "off" : "on"));
        }
        catch (Exception ex)
        {
            Status = T("Tune.Failed", ex.Message);
            ChangeLog.Error(ex.Message);
        }
        finally
        {
            IsBusy = false;
            row.Refresh();
        }
    }

    public async Task RestoreHwAsync(DiscordRow row)
    {
        var running = DiscordService.IsRunning(row.Install);
        IsBusy = true;
        BusyText = T("Tune.Busy.Hw");
        try
        {
            if (running)
                await DiscordService.CloseAsync(row.Install);

            await Task.Run(() => DiscordService.RestoreHardwareAcceleration(row.Install));
            if (running)
                DiscordService.Start(row.Install);

            Status = T("Tune.Hw.Restored", row.Name);
            ChangeLog.Info(T("Log.DiscordHw", row.Name, "restored"));
        }
        catch (Exception ex)
        {
            Status = T("Tune.Failed", ex.Message);
            ChangeLog.Error(ex.Message);
        }
        finally
        {
            IsBusy = false;
            row.Refresh();
        }
    }

    // ------------------------------------------------------------------ Vencord

    public async Task VencordAsync(DiscordRow row, string action)
    {
        var settings = SettingsService.Current.AppTuning;

        if (action == "install")
        {
            var answer = Dialogs.Show(T("Tune.Vencord.Tos"), T("Tune.Vencord.TosTitle"), MessageBoxButton.YesNo, MessageBoxImage.Warning,
                new Dictionary<MessageBoxResult, string> { [MessageBoxResult.Yes] = T("Tune.Vencord.TosYes"), [MessageBoxResult.No] = T("Common.Cancel") });
            if (answer != MessageBoxResult.Yes)
                return;
        }
        else if (action == "uninstall"
                 && Dialogs.Show(T("Tune.Vencord.RemoveConfirm"), row.Name, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        IsBusy = true;
        var wasRunning = DiscordService.IsRunning(row.Install);
        try
        {
            // 1. El instalador oficial de Vencord (se descarga una vez y se renueva si sale una versión nueva).
            BusyText = T("Tune.Busy.Download");
            var release = await DiscordService.LatestCliAsync();
            if (!DiscordService.CliInstalled || settings.VencordCliTag != release.Tag)
            {
                await DiscordService.DownloadCliAsync(release);
                settings.VencordCliTag = release.Tag;
                SettingsService.Save();
            }

            // 2. Discord tiene que estar cerrado mientras se parchea.
            BusyText = T("Tune.Busy.Patch");
            if (wasRunning)
                await DiscordService.CloseAsync(row.Install);

            var result = await Task.Run(() => DiscordService.RunCli(action, row.Install));

            // 3. Se comprueba lo que quedó en disco (no solo lo que dijo el instalador).
            var after = DiscordService.Find().FirstOrDefault(d => d.Branch == row.Install.Branch);
            var patched = after?.IsPatched ?? false;
            var ok = result.Success && (action == "uninstall" ? !patched : patched);

            if (ok && action != "uninstall")
            {
                // 4. Se pone encima el Vencord que trae la app (con el plugin de pantalla completa) y se activa el plugin.
                await Task.Run(DiscordService.ApplyBundle);
            }

            if (ok)
            {
                if (action == "uninstall")
                    settings.VencordBranches.RemoveAll(b => b == row.Install.Branch);
                else if (!settings.VencordBranches.Contains(row.Install.Branch))
                    settings.VencordBranches.Add(row.Install.Branch);

                SettingsService.Save();
                Status = T($"Tune.Vencord.Done.{action}", row.Name);
                ChangeLog.Info(T("Log.Vencord", action, row.Name));
            }
            else
            {
                var tail = string.Join(" ", result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).TakeLast(2));
                Status = T("Tune.Failed", tail.Length > 0 ? tail : $"exit {result.ExitCode}");
                ChangeLog.Error(T("Log.VencordFailed", action, row.Name, result.ExitCode));
            }
        }
        catch (Exception ex)
        {
            Status = T("Tune.Failed", ex.Message);
            ChangeLog.Error(ex.Message);
        }
        finally
        {
            if (wasRunning)
                DiscordService.Start(row.Install);

            IsBusy = false;
            Reload();
        }
    }
}
