using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using CommunityToolkit.Mvvm.Input;
using WinForge.Core.Common;
using WinForge.Core.Startup;
using WinForge.Services;

namespace WinForge.ViewModels;

/// <summary>Contrato de las vistas que solo deben trabajar mientras están en pantalla (no en segundo plano ni en otra pestaña).</summary>
public interface IActivatable
{
    void SetActive(bool active);
}

public sealed class StartupItem : LocalizedObject
{
    private readonly StartupEntry _entry;
    private readonly Action<StartupItem, bool> _toggle;
    private bool _busy;

    public StartupItem(StartupEntry entry, Action<StartupItem, bool> toggle, Action<StartupItem>? remove = null)
    {
        _entry = entry;
        _toggle = toggle;
        OpenLocationCommand = new RelayCommand(OpenLocation, () => _entry.FileExists);

        // Solo se pueden quitar las entradas que añadió esta app; las demás se desactivan, pero nunca se borran.
        IsRemovable = remove is not null;
        RemoveCommand = new RelayCommand(() => remove?.Invoke(this));
    }

    public bool IsRemovable { get; }
    public RelayCommand RemoveCommand { get; }

    public StartupEntry Entry => _entry;
    public string Name => _entry.Name;
    public string Publisher => string.IsNullOrWhiteSpace(_entry.Publisher) ? T("Startup.UnknownPublisher") : _entry.Publisher;
    public string Description => _entry.Description;
    public string Path => _entry.FilePath ?? _entry.Command;
    public bool FileMissing => !_entry.FileExists && _entry.FilePath is not null;
    public RelayCommand OpenLocationCommand { get; }

    public string SourceLabel => _entry.Source switch
    {
        StartupSource.RegistryUser => T("Startup.Source.User"),
        StartupSource.RegistryMachine or StartupSource.RegistryMachine32 => T("Startup.Source.Machine"),
        _ => T("Startup.Source.Folder"),
    };

    public bool IsBusy
    {
        get => _busy;
        set
        {
            if (SetProperty(ref _busy, value))
                OnPropertyChanged(nameof(IsIdle));
        }
    }

    public bool IsIdle => !_busy;

    public bool Enabled
    {
        get => _entry.Enabled;
        set
        {
            if (_entry.Enabled == value || _busy)
                return;

            _toggle(this, value);
        }
    }

    public void Refresh() => OnPropertyChanged(string.Empty);

    private void OpenLocation()
    {
        if (_entry.FilePath is { } path)
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
    }
}

/// <summary>Vista "Inicio": programas que arrancan con Windows, con interruptor para cada uno (sin borrar nada).</summary>
public sealed class StartupViewModel : LocalizedObject
{
    private bool _loading;
    private string _status = string.Empty;

    public StartupViewModel()
    {
        RefreshCommand = new AsyncRelayCommand(LoadAsync, () => !_loading);
        AddCommand = new AsyncRelayCommand(AddAsync, () => !_loading);
    }

    public ObservableCollection<StartupItem> Items { get; } = new();
    public AsyncRelayCommand RefreshCommand { get; }
    public AsyncRelayCommand AddCommand { get; }

    public bool IsLoading
    {
        get => _loading;
        private set
        {
            if (SetProperty(ref _loading, value))
            {
                RefreshCommand.NotifyCanExecuteChanged();
                AddCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public string StatusText { get => _status; private set => SetProperty(ref _status, value); }

    public string SummaryText => T("Startup.Summary", Items.Count(i => i.Enabled), Items.Count);

    public async Task LoadAsync()
    {
        IsLoading = true;
        try
        {
            var entries = await Task.Run(StartupManager.Load);
            var added = SettingsService.Current.StartupAdded;
            Items.Clear();
            foreach (var entry in entries)
            {
                var removable = entry.Source == StartupSource.RegistryUser && added.Contains(entry.Name, StringComparer.OrdinalIgnoreCase);
                Items.Add(new StartupItem(entry, Toggle, removable ? Remove : null));
            }

            StatusText = string.Empty;
        }
        catch (Exception ex)
        {
            StatusText = ex.Message;
        }
        finally
        {
            IsLoading = false;
            OnPropertyChanged(nameof(SummaryText));
        }
    }

    /// <summary>Abre el diálogo con los programas instalados y añade al inicio los que se marquen.</summary>
    private async Task AddAsync()
    {
        var dialog = new Views.AddStartupWindow(new AddStartupViewModel(Items.Select(i => i.Entry)))
        {
            Owner = Application.Current.MainWindow,
        };

        if (dialog.ShowDialog() != true || dialog.DataContext is not AddStartupViewModel model)
            return;

        var apps = model.Selected;
        var names = new List<string>();
        try
        {
            names = await Task.Run(() => apps.Select(a => StartupManager.Add(a.Name, a.Command)).ToList());
        }
        catch (Exception ex)
        {
            StatusText = ex.Message;
            ChangeLog.Error(ex.Message);
        }

        foreach (var name in names)
        {
            SettingsService.Current.StartupAdded.Add(name);
            ChangeLog.Info(T("Log.StartupAdded", name));
        }

        if (names.Count > 0)
        {
            SettingsService.Save();
            await LoadAsync();
            StatusText = string.Empty;
        }
    }

    private async void Remove(StartupItem item)
    {
        try
        {
            await Task.Run(() => StartupManager.Remove(item.Entry));
            SettingsService.Current.StartupAdded.RemoveAll(n => n.Equals(item.Name, StringComparison.OrdinalIgnoreCase));
            SettingsService.Save();
            ChangeLog.Info(T("Log.StartupRemoved", item.Name));
            Items.Remove(item);
            OnPropertyChanged(nameof(SummaryText));
        }
        catch (Exception ex)
        {
            StatusText = $"{item.Name}: {ex.Message}";
            ChangeLog.Error(StatusText);
        }
    }

    private async void Toggle(StartupItem item, bool enabled)
    {
        item.IsBusy = true;
        try
        {
            await Task.Run(() => StartupManager.SetEnabled(item.Entry, enabled));
            ChangeLog.Info(T(enabled ? "Log.StartupEnabled" : "Log.StartupDisabled", item.Name));
            StatusText = string.Empty;
        }
        catch (Exception ex)
        {
            StatusText = $"{item.Name}: {ex.Message}";
            ChangeLog.Error(StatusText);
        }
        finally
        {
            item.IsBusy = false;
            item.Refresh(); // vuelve a leer el estado real del interruptor
            OnPropertyChanged(nameof(SummaryText));
        }
    }
}
