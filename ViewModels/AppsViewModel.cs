using WinForge.Views;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Data;
using CommunityToolkit.Mvvm.Input;
using WinForge.Core.Apps;
using WinForge.Core.Common;
using WinForge.Core.Memory;

namespace WinForge.ViewModels;

/// <summary>Una fila de la lista: un programa clásico o una app de la Store, con su botón de desinstalar.</summary>
public sealed class AppItem : LocalizedObject
{
    private bool _isSelected;
    private bool _isBusy;
    private string _note = string.Empty;

    public AppItem(AppEntry entry, Action selectionChanged, Func<AppItem, Task> uninstall)
    {
        Entry = entry;
        SelectionChanged = selectionChanged;
        UninstallCommand = new AsyncRelayCommand(() => uninstall(this), () => entry.CanUninstall && !_isBusy);
    }

    public AppEntry Entry { get; }
    public Action SelectionChanged { get; }
    public AsyncRelayCommand UninstallCommand { get; }

    public string Name => Entry.Name;
    public string Publisher => Entry.Publisher;
    public bool IsStore => Entry.IsStore;
    public bool IsWindowsApp => Entry.IsWindowsApp;
    public bool Recommended => Entry.Recommended;
    public bool HasWarning => Entry.Warning is not null;
    public bool CanUninstall => Entry.CanUninstall;

    // Para ordenar con SortDescription.
    public long SizeBytes => Entry.SizeBytes;
    public DateTime InstallDateSort => Entry.InstallDate ?? DateTime.MinValue;

    /// <summary>Solo las apps de la Store se pueden marcar para quitarlas varias de una vez (los programas clásicos abren su propio asistente).</summary>
    public bool CanSelect => Entry.IsStore && Entry.CanUninstall;

    public string KindText => T(Entry.IsStore ? "Apps.Kind.Store" : "Apps.Kind.Desktop");

    public string Details
    {
        get
        {
            var parts = new List<string>();
            if (Entry.Publisher.Length > 0)
                parts.Add(Entry.Publisher);
            if (Entry.Version.Length > 0)
                parts.Add(Entry.Version);
            parts.Add(KindText);
            return string.Join("  ·  ", parts);
        }
    }

    public string SizeText => Entry.SizeBytes > 0 ? ByteFormat.Format((ulong)Entry.SizeBytes) : string.Empty;
    public string DateText => Entry.InstallDate is { } date ? date.ToString("d") : string.Empty;

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (CanSelect && SetProperty(ref _isSelected, value))
                SelectionChanged();
        }
    }

    public bool IsBusy
    {
        get => _isBusy;
        set
        {
            if (SetProperty(ref _isBusy, value))
                UninstallCommand.NotifyCanExecuteChanged();
        }
    }

    /// <summary>Lo que está pasando con esta fila ("Desinstalador abierto…").</summary>
    public string Note
    {
        get => _note;
        set
        {
            if (SetProperty(ref _note, value))
                OnPropertyChanged(nameof(HasNote));
        }
    }

    public bool HasNote => _note.Length > 0;
}

/// <summary>Una línea de la lista de restos: casilla, ruta y tamaño.</summary>
public sealed class LeftoverRow : LocalizedObject
{
    private bool _isChecked = true;

    public LeftoverRow(Leftover leftover) => Leftover = leftover;

    public Leftover Leftover { get; }
    public bool IsChecked { get => _isChecked; set => SetProperty(ref _isChecked, value); }
    public string Path => Leftover.Path;
    public string KindText => T(Leftover.Kind == LeftoverKind.Folder ? "Apps.Leftovers.Folder" : "Apps.Leftovers.Registry");

    public string Detail => Leftover.Kind == LeftoverKind.Folder
        ? T("Apps.Leftovers.FolderDetail", ByteFormat.Format((ulong)Leftover.Bytes), Leftover.Files)
        : T("Apps.Leftovers.RegistryDetail");
}

public sealed class AppsTab : LocalizedObject
{
    public AppsTab(string key) => Key = key;

    public string Key { get; }
    public string Title => T($"Apps.Tab.{Key}");
}

/// <summary>
/// Vista "Apps": desinstalar cualquier programa (clásico o de la Store), con una pestaña de todas las apps, otra solo con las de
/// Windows (Microsoft), buscador y orden por nombre, tamaño o fecha.
/// </summary>
public sealed class AppsViewModel : LocalizedObject
{
    private readonly ICollectionView _view;
    private bool _busy;
    private bool _loaded;
    private string _status = string.Empty;
    private string _search = string.Empty;
    private string _sort = "Name";
    private AppsTab _selectedTab;

    public AppsViewModel()
    {
        Tabs = new ObservableCollection<AppsTab> { new("All"), new("Windows") };
        _selectedTab = Tabs[0];

        _view = CollectionViewSource.GetDefaultView(Items);
        _view.Filter = o => Matches((AppItem)o);
        ApplySort();

        LoadCommand = new AsyncRelayCommand(LoadAsync, () => !IsBusy);
        RemoveCommand = new AsyncRelayCommand(RemoveSelectedAsync, () => !IsBusy && SelectedCount > 0);
        SelectRecommendedCommand = new RelayCommand(() => SetSelection(a => a.Recommended && a.IsWindowsApp));
        SelectNoneCommand = new RelayCommand(() => SetSelection(_ => false));
        ClearSearchCommand = new RelayCommand(() => SearchText = string.Empty);
    }

    public ObservableCollection<AppItem> Items { get; } = new();
    public ObservableCollection<AppsTab> Tabs { get; }

    public AsyncRelayCommand LoadCommand { get; }
    public AsyncRelayCommand RemoveCommand { get; }
    public RelayCommand SelectRecommendedCommand { get; }
    public RelayCommand SelectNoneCommand { get; }
    public RelayCommand ClearSearchCommand { get; }

    public IReadOnlyList<string> SortKeys { get; } = new[] { "Name", "Size", "Date" };

    public string SortKey
    {
        get => _sort;
        set
        {
            if (SetProperty(ref _sort, value))
                ApplySort();
        }
    }

    public AppsTab SelectedTab
    {
        get => _selectedTab;
        set
        {
            if (value is null || !SetProperty(ref _selectedTab, value))
                return;

            Refilter();
            OnPropertyChanged(nameof(IsWindowsTab));
        }
    }

    public bool IsWindowsTab => _selectedTab.Key == "Windows";

    public string SearchText
    {
        get => _search;
        set
        {
            if (SetProperty(ref _search, value))
            {
                Refilter();
                OnPropertyChanged(nameof(HasSearch));
            }
        }
    }

    public bool HasSearch => _search.Length > 0;

    public bool IsBusy
    {
        get => _busy;
        private set
        {
            if (SetProperty(ref _busy, value))
            {
                LoadCommand.NotifyCanExecuteChanged();
                RemoveCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public bool IsLoaded { get => _loaded; private set => SetProperty(ref _loaded, value); }
    public string StatusText { get => _status; private set => SetProperty(ref _status, value); }

    public int SelectedCount => Items.Count(i => i.IsSelected);
    public string SelectedText => T("Apps.Selected", SelectedCount);
    public bool HasSelection => SelectedCount > 0;

    /// <summary>Cuántas apps se muestran ahora (con la pestaña y la búsqueda) de las que hay.</summary>
    public string ShowingText => T("Apps.Showing", _view.Cast<object>().Count(), Items.Count);

    public bool NothingFound => IsLoaded && !_view.Cast<object>().Any();

    // ------------------------------------------------------------------- filtro

    private static string Normalize(string text) => SearchViewModel.Normalize(text);

    private bool Matches(AppItem item)
    {
        if (IsWindowsTab && !item.IsWindowsApp)
            return false;

        if (_search.Length == 0)
            return true;

        // Todas las palabras escritas deben estar en el nombre, el editor o la versión (sin acentos ni mayúsculas).
        var haystack = Normalize($"{item.Name} {item.Publisher} {item.Entry.Version}");
        return Normalize(_search).Split(' ', StringSplitOptions.RemoveEmptyEntries).All(t => haystack.Contains(t, StringComparison.Ordinal));
    }

    private void Refilter()
    {
        _view.Refresh();
        OnPropertyChanged(nameof(ShowingText));
        OnPropertyChanged(nameof(NothingFound));
    }

    private void ApplySort()
    {
        _view.SortDescriptions.Clear();
        switch (_sort)
        {
            case "Size":
                _view.SortDescriptions.Add(new SortDescription(nameof(AppItem.SizeBytes), ListSortDirection.Descending));
                break;
            case "Date":
                _view.SortDescriptions.Add(new SortDescription(nameof(AppItem.InstallDateSort), ListSortDirection.Descending));
                break;
        }

        _view.SortDescriptions.Add(new SortDescription(nameof(AppItem.Name), ListSortDirection.Ascending));
    }

    // ------------------------------------------------------------------- carga

    private void SetSelection(Func<AppItem, bool> selector)
    {
        foreach (var item in Items)
            item.IsSelected = selector(item);
    }

    private void UpdateSelection()
    {
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(SelectedText));
        OnPropertyChanged(nameof(HasSelection));
        RemoveCommand.NotifyCanExecuteChanged();
    }

    public async Task LoadAsync()
    {
        IsBusy = true;
        StatusText = T("Apps.Loading");
        try
        {
            var desktopTask = Task.Run(InstalledPrograms.LoadDesktop);
            var storeTask = Task.Run(() =>
            {
                try
                {
                    return AppxManager.Load();
                }
                catch (Exception ex)
                {
                    ChangeLog.Warning(ex.Message);
                    return new List<AppxApp>();
                }
            });

            var entries = new List<AppEntry>(await desktopTask);
            foreach (var app in await storeTask)
                entries.Add(ToEntry(app));

            Items.Clear();
            foreach (var entry in entries)
                Items.Add(new AppItem(entry, UpdateSelection, UninstallAsync));

            IsLoaded = true;
            StatusText = T("Apps.Loaded", Items.Count(i => !i.IsStore), Items.Count(i => i.IsStore));
        }
        catch (Exception ex)
        {
            StatusText = ex.Message;
            ChangeLog.Error(ex.Message);
        }
        finally
        {
            IsBusy = false;
            UpdateSelection();
            Refilter();
        }
    }

    /// <summary>Las apps de Microsoft/Windows son las de la pestaña "Apps de Windows".</summary>
    private static AppEntry ToEntry(AppxApp app)
    {
        var isWindows = app.Recommended
                        || app.Publisher.Contains("Microsoft", StringComparison.OrdinalIgnoreCase)
                        || app.Name.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase)
                        || app.Name.StartsWith("MicrosoftWindows.", StringComparison.OrdinalIgnoreCase)
                        || app.Name.StartsWith("Windows.", StringComparison.OrdinalIgnoreCase);

        return new AppEntry(ProgramKind.Store, app.FullName, app.Display, app.Publisher, app.Version, null, 0, null, null,
            isWindows, app.Recommended, CanUninstall: true, Warning: null, InstallLocation: null);
    }

    // ------------------------------------------------------------ desinstalar

    /// <summary>Desinstala un programa. Los clásicos abren su propio asistente (se sigue sus pasos); las apps de la Store se quitan solas.</summary>
    private async Task UninstallAsync(AppItem item)
    {
        var message = item.HasWarning
            ? T("Apps.Confirm.Shared", item.Name)
            : T("Apps.Confirm.One", item.Name);

        if (Dialogs.Show(message, T("Common.ConfirmTitle"), MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        item.IsBusy = true;
        try
        {
            if (item.IsStore)
            {
                item.Note = T("Apps.Removing");
                await Task.Run(() => AppxManager.Remove(AppxFrom(item)));
                ChangeLog.Info(T("Log.AppRemoved", item.Name));
                Items.Remove(item);
                StatusText = T("Apps.Gone", item.Name);
                return;
            }

            // Clásico: se abre su desinstalador y se vigila hasta que desaparezca de la lista de programas instalados.
            using var process = InstalledPrograms.StartUninstaller(item.Entry);
            ChangeLog.Info(T("Log.AppUninstallStarted", item.Name));
            item.Note = T("Apps.UninstallerOpened");
            StatusText = T("Apps.UninstallerOpenedStatus", item.Name);

            switch (await WaitForUninstallAsync(item.Entry, process?.Id))
            {
                case UninstallOutcome.Removed:
                    ChangeLog.Info(T("Log.AppRemoved", item.Name));
                    Items.Remove(item);
                    StatusText = T("Apps.Gone", item.Name);
                    _ = ScanLeftoversAsync(item.Entry);
                    break;
                case UninstallOutcome.Cancelled:
                    // El asistente se cerró sin desinstalar: la fila vuelve a su estado normal, lista para intentarlo otra vez.
                    item.Note = string.Empty;
                    StatusText = T("Apps.UninstallCancelled", item.Name);
                    ChangeLog.Info(T("Log.AppUninstallCancelled", item.Name));
                    break;
                default:
                    item.Note = T("Apps.StillInstalled");
                    break;
            }
        }
        catch (Exception ex)
        {
            item.Note = ex.Message;
            ChangeLog.Error(T("Log.AppRemoveFailed", item.Name, ex.Message));
        }
        finally
        {
            item.IsBusy = false;
            UpdateSelection();
            Refilter();
        }
    }

    // ------------------------------------------------------------ restos de un programa desinstalado

    public ObservableCollection<LeftoverRow> Leftovers { get; } = new();
    private string _leftoversApp = string.Empty;
    private bool _leftoversBusy;
    private string _leftoversStatus = string.Empty;

    public bool HasLeftovers => Leftovers.Count > 0;
    public string LeftoversTitle => T("Apps.Leftovers.Title", _leftoversApp);
    public string LeftoversStatus { get => _leftoversStatus; private set => SetProperty(ref _leftoversStatus, value); }
    public bool LeftoversBusy { get => _leftoversBusy; private set => SetProperty(ref _leftoversBusy, value); }

    private RelayCommand? _removeLeftovers;
    private RelayCommand? _dismissLeftovers;
    public RelayCommand RemoveLeftoversCommand => _removeLeftovers ??= new RelayCommand(() => _ = RemoveLeftoversAsync(), () => !LeftoversBusy && Leftovers.Any(l => l.IsChecked));
    public RelayCommand DismissLeftoversCommand => _dismissLeftovers ??= new RelayCommand(DismissLeftovers);

    public string LeftoversSummary
    {
        get
        {
            var bytes = Leftovers.Where(l => l.IsChecked).Sum(l => l.Leftover.Bytes);
            return T("Apps.Leftovers.Summary", Leftovers.Count(l => l.IsChecked), ByteFormat.Format((ulong)bytes));
        }
    }

    private async Task ScanLeftoversAsync(AppEntry entry)
    {
        try
        {
            var others = Items.Select(i => i.Entry).ToList();
            var found = await Task.Run(() => LeftoverScanner.Scan(entry, others));
            if (found.Count == 0)
            {
                StatusText = T("Apps.Gone", entry.Name) + "  " + T("Apps.Leftovers.None");
                return;
            }

            _leftoversApp = entry.Name;
            Leftovers.Clear();
            foreach (var leftover in found)
            {
                var row = new LeftoverRow(leftover);
                row.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(LeftoverRow.IsChecked))
                    {
                        OnPropertyChanged(nameof(LeftoversSummary));
                        RemoveLeftoversCommand.NotifyCanExecuteChanged();
                    }
                };
                Leftovers.Add(row);
            }

            LeftoversStatus = string.Empty;
            OnPropertyChanged(nameof(HasLeftovers));
            OnPropertyChanged(nameof(LeftoversTitle));
            OnPropertyChanged(nameof(LeftoversSummary));
            RemoveLeftoversCommand.NotifyCanExecuteChanged();
        }
        catch (Exception ex)
        {
            ChangeLog.Warning(ex.Message);
        }
    }

    private async Task RemoveLeftoversAsync()
    {
        var chosen = Leftovers.Where(l => l.IsChecked).ToList();
        if (chosen.Count == 0)
            return;

        var answer = Dialogs.Show(T("Apps.Leftovers.Confirm", chosen.Count), T("Common.ConfirmTitle"), MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
            return;

        LeftoversBusy = true;
        RemoveLeftoversCommand.NotifyCanExecuteChanged();
        var ok = 0;
        var failed = new List<string>();
        try
        {
            foreach (var row in chosen)
            {
                var error = await Task.Run(() => row.Leftover.Kind == LeftoverKind.Folder
                    ? LeftoverScanner.RemoveFolder(row.Leftover.Path)
                    : LeftoverScanner.RemoveRegistryKey(row.Leftover.Path, _leftoversApp));

                if (error is null)
                {
                    ok++;
                    Leftovers.Remove(row);
                    ChangeLog.Info(T("Log.LeftoverRemoved", row.Leftover.Path));
                }
                else
                {
                    failed.Add(row.Leftover.Path + ": " + error);
                    ChangeLog.Warning(T("Log.LeftoverFailed", row.Leftover.Path, error));
                }
            }

            LeftoversStatus = failed.Count == 0 ? T("Apps.Leftovers.Done", ok) : T("Apps.Leftovers.DonePartial", ok, failed.Count);
            if (!Leftovers.Any())
                OnPropertyChanged(nameof(HasLeftovers));
        }
        finally
        {
            LeftoversBusy = false;
            OnPropertyChanged(nameof(LeftoversSummary));
            RemoveLeftoversCommand.NotifyCanExecuteChanged();
        }
    }

    private void DismissLeftovers()
    {
        Leftovers.Clear();
        LeftoversStatus = string.Empty;
        OnPropertyChanged(nameof(HasLeftovers));
    }

    private enum UninstallOutcome { Removed, Cancelled, TimedOut }

    /// <summary>
    /// Espera a que el programa deje de figurar como instalado (hasta 30 min). Si el asistente y todo lo que lanzó se cierran
    /// y el programa sigue instalado (se canceló), termina enseguida en vez de quedarse esperando.
    /// </summary>
    private static async Task<UninstallOutcome> WaitForUninstallAsync(AppEntry entry, int? rootPid)
    {
        var tree = rootPid is { } pid ? new ProcessTree(pid) : null;
        var deadline = DateTime.UtcNow.AddMinutes(30);
        var closedChecks = 0;

        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(1000);
            if (!await Task.Run(() => InstalledPrograms.IsStillInstalled(entry)))
                return UninstallOutcome.Removed;

            if (tree is null)
                continue;

            // Cerrado = ningún proceso del desinstalador sigue vivo, varias veces seguidas (algunos se relanzan a sí mismos).
            closedChecks = await Task.Run(tree.AnyAlive) ? 0 : closedChecks + 1;
            if (closedChecks < 3)
                continue;

            // Margen final: algunos instaladores terminan de borrar su clave justo después de cerrarse.
            await Task.Delay(2000);
            return await Task.Run(() => InstalledPrograms.IsStillInstalled(entry)) ? UninstallOutcome.Cancelled : UninstallOutcome.Removed;
        }

        return UninstallOutcome.TimedOut;
    }

    private static AppxApp AppxFrom(AppItem item) =>
        new(item.Entry.Id, item.Entry.Id, item.Publisher, item.Entry.Version, item.Recommended, item.Name);

    private async Task RemoveSelectedAsync()
    {
        var selected = Items.Where(i => i.IsSelected).ToList();
        var answer = Dialogs.Show(T("Apps.Confirm", selected.Count), T("Common.ConfirmTitle"),
            MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes)
            return;

        IsBusy = true;
        int removed = 0, failed = 0;
        try
        {
            for (var i = 0; i < selected.Count; i++)
            {
                var item = selected[i];
                StatusText = $"{T("Apps.Removing")} {i + 1}/{selected.Count}: {item.Name}";
                try
                {
                    await Task.Run(() => AppxManager.Remove(AppxFrom(item)));
                    removed++;
                    ChangeLog.Info(T("Log.AppRemoved", item.Name));
                }
                catch (Exception ex)
                {
                    failed++;
                    ChangeLog.Error(T("Log.AppRemoveFailed", item.Name, ex.Message));
                }
            }
        }
        finally
        {
            IsBusy = false;
        }

        await LoadAsync();
        StatusText = T("Apps.Done", removed, failed);
    }
}
