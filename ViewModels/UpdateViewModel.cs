using System.Windows;
using CommunityToolkit.Mvvm.Input;
using WinForge.Core.Common;
using WinForge.Core.Update;
using WinForge.Services;
using WinForge.Views;

namespace WinForge.ViewModels;

/// <summary>Actualizaciones de la app: buscar una versión nueva, descargarla con su comprobación y reinstalarse encima en silencio.</summary>
public sealed class UpdateViewModel : LocalizedObject
{
    private UpdateInfo? _available;
    private bool _busy;
    private string _status = string.Empty;
    private double _progress;
    private bool _downloading;

    public UpdateViewModel()
    {
        CheckCommand = new AsyncRelayCommand(() => CheckAsync(manual: true), () => !_busy);
        InstallCommand = new AsyncRelayCommand(InstallAsync, () => !_busy && _available is not null);
        ShowNotesCommand = new RelayCommand(ShowNotes, () => _available is not null);
    }

    public AsyncRelayCommand CheckCommand { get; }
    public AsyncRelayCommand InstallCommand { get; }
    public RelayCommand ShowNotesCommand { get; }

    public bool IsConfigured => UpdateService.IsConfigured;
    public bool NotConfigured => !UpdateService.IsConfigured;
    public string CurrentVersion => UpdateService.CurrentVersionText;

    public bool HasUpdate => _available is not null;
    public string AvailableTitle => _available is null ? string.Empty : T("Update.Available", _available.Version.ToString(3));
    public string Notes => _available?.Notes ?? string.Empty;

    public bool IsBusy => _busy;
    public bool IsDownloading { get => _downloading; private set => SetProperty(ref _downloading, value); }
    public double Progress { get => _progress; private set => SetProperty(ref _progress, value); }
    public string Status { get => _status; private set => SetProperty(ref _status, value); }

    public bool AutoCheck
    {
        get => SettingsService.Current.General.AutoCheckUpdates;
        set
        {
            SettingsService.Current.General.AutoCheckUpdates = value;
            SettingsService.Save();
            OnPropertyChanged(nameof(AutoCheck));
        }
    }

    public string LastCheckText => SettingsService.Current.General.LastUpdateCheck == default
        ? T("Update.NeverChecked")
        : T("Update.LastChecked", SettingsService.Current.General.LastUpdateCheck);

    private void SetBusy(bool busy)
    {
        _busy = busy;
        OnPropertyChanged(nameof(IsBusy));
        CheckCommand.NotifyCanExecuteChanged();
        InstallCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Al abrir la app: busca en segundo plano (como mucho una vez al día) sin molestar si no hay nada.</summary>
    public async Task AutoCheckAsync()
    {
        var general = SettingsService.Current.General;
        if (!general.AutoCheckUpdates || !UpdateService.IsConfigured || (DateTime.Now - general.LastUpdateCheck).TotalHours < 24)
            return;

        await Task.Delay(TimeSpan.FromSeconds(12));
        await CheckAsync(manual: false);
    }

    public async Task CheckAsync(bool manual)
    {
        if (_busy)
            return;

        if (!UpdateService.IsConfigured)
        {
            if (manual)
                Status = T("Update.NotConfigured");
            return;
        }

        SetBusy(true);
        if (manual)
            Status = T("Update.Checking");

        try
        {
            _available = await UpdateService.CheckAsync();
            SettingsService.Current.General.LastUpdateCheck = DateTime.Now;
            SettingsService.Save();

            if (_available is not null)
            {
                Status = string.Empty;
                ChangeLog.Info(T("Log.UpdateAvailable", _available.Version.ToString(3)));
            }
            else if (manual)
            {
                Status = T("Update.UpToDate", CurrentVersion);
            }
        }
        catch (Exception ex)
        {
            // Una comprobación automática que falla (sin internet…) no molesta; la manual explica por qué.
            if (manual)
                Status = T("Update.CheckFailed", ex.Message);
        }
        finally
        {
            SetBusy(false);
            OnPropertyChanged(nameof(HasUpdate));
            OnPropertyChanged(nameof(AvailableTitle));
            OnPropertyChanged(nameof(Notes));
            OnPropertyChanged(nameof(LastCheckText));
            InstallCommand.NotifyCanExecuteChanged();
            ShowNotesCommand.NotifyCanExecuteChanged();
        }
    }

    private void ShowNotes()
    {
        if (_available is null)
            return;

        var notes = string.IsNullOrWhiteSpace(_available.Notes) ? T("Update.NoNotes") : _available.Notes;
        Dialogs.Show(notes, T("Update.Available", _available.Version.ToString(3)), MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private async Task InstallAsync()
    {
        if (_available is not { } info)
            return;

        var answer = Dialogs.Show(T("Update.Confirm", info.Version.ToString(3)), T("Common.ConfirmTitle"), MessageBoxButton.YesNo, MessageBoxImage.Question,
            new Dictionary<MessageBoxResult, string> { [MessageBoxResult.Yes] = T("Update.ConfirmYes"), [MessageBoxResult.No] = T("Common.Cancel") });
        if (answer != MessageBoxResult.Yes)
            return;

        SetBusy(true);
        IsDownloading = true;
        Progress = 0;
        Status = T("Update.Downloading");
        try
        {
            var progress = new Progress<double>(value => Progress = value);
            var path = await UpdateService.DownloadAsync(info, progress, CancellationToken.None);

            Status = T("Update.Installing");
            ChangeLog.Info(T("Log.UpdateInstalling", info.Version.ToString(3)));
            UpdateService.LaunchInstaller(path);

            // El instalador necesita que la app esté cerrada: se cierra y él mismo la vuelve a abrir al terminar.
            ((App)Application.Current).ExitApp();
        }
        catch (Exception ex)
        {
            Status = ex is System.IO.InvalidDataException
                ? T("Update.ChecksumFailed")
                : ex is System.ComponentModel.Win32Exception { NativeErrorCode: 1223 }
                    ? T("Update.Cancelled")
                    : T("Update.Failed", ex.Message);
            ChangeLog.Error(Status);
            SetBusy(false);
            IsDownloading = false;
        }
    }
}
