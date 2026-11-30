using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows.Data;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using WinForge.Core.Startup;

namespace WinForge.ViewModels;

/// <summary>Un programa de la lista del diálogo "Agregar al inicio".</summary>
public sealed class AppChoice : LocalizedObject
{
    private bool _selected;

    public AppChoice(InstalledApp app, bool alreadyInStartup)
    {
        App = app;
        AlreadyInStartup = alreadyInStartup;
    }

    public InstalledApp App { get; }
    public string Name => App.Name;
    public bool AlreadyInStartup { get; }
    public bool CanSelect => !AlreadyInStartup;
    public string Detail => App.IsStoreApp ? T("Startup.Add.Store") : App.ExePath ?? App.Command;
    public string Note => AlreadyInStartup ? T("Startup.Add.Already") : string.Empty;

    public bool IsSelected
    {
        get => _selected;
        set
        {
            if (!AlreadyInStartup && SetProperty(ref _selected, value))
                SelectionChanged?.Invoke();
        }
    }

    public event Action? SelectionChanged;
}

/// <summary>Diálogo para añadir programas al inicio: lista de los instalados (con buscador) o cualquier .exe del equipo.</summary>
public sealed class AddStartupViewModel : LocalizedObject
{
    private readonly ICollectionView _view;
    private readonly HashSet<string> _existingPaths;
    private readonly HashSet<string> _existingCommands;
    private string _search = string.Empty;
    private bool _loading = true;

    public AddStartupViewModel(IEnumerable<StartupEntry> existing)
    {
        var entries = existing.ToList();
        _existingPaths = entries.Where(e => e.FilePath is not null).Select(e => e.FilePath!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _existingCommands = entries.Select(e => e.Command).ToHashSet(StringComparer.OrdinalIgnoreCase);

        _view = CollectionViewSource.GetDefaultView(Apps);
        _view.Filter = item => Matches((AppChoice)item);

        BrowseCommand = new RelayCommand(Browse);
        ConfirmCommand = new RelayCommand(() => CloseRequested?.Invoke(true), () => SelectedCount > 0);
        CancelCommand = new RelayCommand(() => CloseRequested?.Invoke(false));
    }

    public ObservableCollection<AppChoice> Apps { get; } = new();
    public RelayCommand BrowseCommand { get; }
    public RelayCommand ConfirmCommand { get; }
    public RelayCommand CancelCommand { get; }

    /// <summary>true = el usuario aceptó; false = canceló.</summary>
    public event Action<bool>? CloseRequested;

    public bool IsLoading
    {
        get => _loading;
        private set
        {
            if (SetProperty(ref _loading, value))
                OnPropertyChanged(nameof(ShowEmpty));
        }
    }

    public string SearchText
    {
        get => _search;
        set
        {
            if (SetProperty(ref _search, value))
            {
                _view.Refresh();
                OnPropertyChanged(nameof(ShowEmpty));
            }
        }
    }

    public int SelectedCount => Apps.Count(a => a.IsSelected);
    public string ConfirmLabel => T("Startup.Add.Confirm", SelectedCount);

    /// <summary>Lista vacía tras buscar (o sin programas): se muestra un mensaje en vez de un hueco.</summary>
    public bool ShowEmpty => !_loading && !Apps.Any(a => Matches(a));

    public List<InstalledApp> Selected => Apps.Where(a => a.IsSelected).Select(a => a.App).ToList();

    public async Task LoadAsync()
    {
        IsLoading = true;
        try
        {
            var apps = await Task.Run(InstalledApps.Load);
            foreach (var app in apps)
                Add(app, select: false);
        }
        finally
        {
            IsLoading = false;
        }
    }

    private bool Matches(AppChoice item) =>
        _search.Length == 0
        || item.Name.Contains(_search, StringComparison.CurrentCultureIgnoreCase)
        || item.Detail.Contains(_search, StringComparison.CurrentCultureIgnoreCase);

    private AppChoice Add(InstalledApp app, bool select)
    {
        var already = (app.ExePath is not null && _existingPaths.Contains(app.ExePath)) || _existingCommands.Contains(app.Command);
        var choice = new AppChoice(app, already);
        choice.SelectionChanged += OnSelectionChanged;
        Apps.Add(choice);

        if (select)
            choice.IsSelected = true;

        return choice;
    }

    private void OnSelectionChanged()
    {
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(ConfirmLabel));
        ConfirmCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Explorador de archivos para elegir un .exe cualquiera del equipo.</summary>
    private void Browse()
    {
        var dialog = new OpenFileDialog
        {
            Title = T("Startup.Browse.Title"),
            Filter = T("Startup.Browse.Filter") + "|*.exe",
            CheckFileExists = true,
        };

        if (dialog.ShowDialog() != true)
            return;

        var path = dialog.FileName;
        var known = Apps.FirstOrDefault(a => string.Equals(a.App.ExePath, path, StringComparison.OrdinalIgnoreCase));
        if (known is not null)
        {
            known.IsSelected = true;
            SearchText = known.Name;
            return;
        }

        var choice = Add(InstalledApps.FromExecutable(path), select: true);
        SearchText = choice.Name;
    }
}
