using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using WinForge.Core.Catalog;
using WinForge.Core.Common;
using WinForge.Views;

namespace WinForge.ViewModels;

public sealed class CatalogTab : LocalizedObject
{
    public CatalogTab(string key, string glyph)
    {
        Key = key;
        Glyph = glyph;
    }

    public string Key { get; }
    public string Glyph { get; }
    public string Title => T($"Catalog.Tab.{Key}");
}

/// <summary>Un programa del catálogo con su casilla, si ya está instalado y cómo va su instalación.</summary>
public sealed class CatalogRow : LocalizedObject
{
    private static readonly Brush GoodBrush = Frozen(0x34, 0xD3, 0x99);
    private static readonly Brush BadBrush = Frozen(0xF8, 0x71, 0x71);
    private static readonly Brush MutedBrush = Frozen(0x9A, 0x9A, 0xA8);
    private static readonly Brush AccentBrush = Frozen(0xA7, 0x8B, 0xFA);

    private static Brush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private bool _isChecked;
    private bool _installed;
    private string _state = string.Empty;
    private Brush _stateBrush = MutedBrush;

    public CatalogRow(CatalogApp app)
    {
        App = app;
    }

    public CatalogApp App { get; }
    public string Id => App.Id;
    public string Name => App.Name;
    public string Description => T(App.DescriptionKey);
    public string Category => T($"Catalog.Tab.{App.Category}");

    public bool Installed
    {
        get => _installed;
        set
        {
            if (SetProperty(ref _installed, value))
            {
                OnPropertyChanged(nameof(CanCheck));
                OnPropertyChanged(nameof(InstalledText));
                if (value)
                    IsChecked = false;
            }
        }
    }

    public bool CanCheck => !_installed;
    public string InstalledText => _installed ? T("Catalog.Installed") : string.Empty;

    public bool IsChecked { get => _isChecked; set => SetProperty(ref _isChecked, value); }

    public string State { get => _state; private set { if (SetProperty(ref _state, value)) OnPropertyChanged(nameof(HasState)); } }
    public bool HasState => _state.Length > 0;
    public Brush StateBrush { get => _stateBrush; private set => SetProperty(ref _stateBrush, value); }

    public void SetState(string text, Brush? brush = null)
    {
        State = text;
        StateBrush = brush ?? MutedBrush;
    }

    public void Done() => SetState(T("Catalog.State.Done"), GoodBrush);
    public void Failed(int code) => SetState(T("Catalog.State.Failed", code), BadBrush);
    public void Waiting() => SetState(T("Catalog.State.Waiting"), MutedBrush);
    public void Working() => SetState(T("Catalog.State.Working"), AccentBrush);
    public void Cancelled() => SetState(T("Catalog.State.Cancelled"), MutedBrush);
}

/// <summary>
/// «Instalar programas»: un catálogo de programas populares que se instalan con winget (el gestor oficial de Windows), en silencio y de uno
/// en uno con su progreso, y un botón para actualizar todos los programas instalados.
/// </summary>
public sealed class CatalogViewModel : LocalizedObject
{
    private static readonly Regex PercentPattern = new(@"(\d{1,3})\s*%", RegexOptions.Compiled);

    private readonly List<CatalogRow> _all = new();
    private CatalogTab _selectedTab;
    private string _search = string.Empty;
    private bool _checkedWinget;
    private bool _hasWinget = true;
    private bool _loadingInstalled;
    private bool _isBusy;
    private string _title = string.Empty;
    private string _step = string.Empty;
    private string _lastLine = string.Empty;
    private double _percent;
    private bool _indeterminate = true;
    private string _status = string.Empty;
    private string _upgradeInfo = string.Empty;
    private CancellationTokenSource? _cts;
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(1) };
    private DateTime _startedAt;

    public CatalogViewModel()
    {
        foreach (var app in CatalogData.All)
        {
            var row = new CatalogRow(app);
            row.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(CatalogRow.IsChecked))
                    RaiseSelection();
            };
            _all.Add(row);
        }

        Tabs = new ObservableCollection<CatalogTab>(new[] { new CatalogTab("All", "") }.Concat(CatalogData.Categories.Select(c => new CatalogTab(c, CategoryGlyph(c)))));
        _selectedTab = Tabs[0];

        InstallCommand = new AsyncRelayCommand(InstallSelectedAsync, () => !IsBusy && _all.Any(r => r.IsChecked && !r.Installed));
        RefreshCommand = new AsyncRelayCommand(LoadInstalledAsync, () => !IsBusy && !_loadingInstalled);
        CheckUpgradesCommand = new AsyncRelayCommand(CheckUpgradesAsync, () => !IsBusy);
        UpgradeAllCommand = new AsyncRelayCommand(UpgradeAllAsync, () => !IsBusy);
        CancelCommand = new RelayCommand(() => _cts?.Cancel(), () => IsBusy);
        GetWingetCommand = new RelayCommand(() => Process.Start(new ProcessStartInfo("ms-windows-store://pdp/?productid=9NBLGGH4NNS1") { UseShellExecute = true }));
        ClearSelectionCommand = new RelayCommand(() =>
        {
            foreach (var row in _all)
                row.IsChecked = false;
        });

        _clock.Tick += (_, _) =>
        {
            OnPropertyChanged(nameof(ElapsedText));
            OnPropertyChanged(nameof(ShowNoLiveHint));
        };

        ApplyFilter();
    }

    private static string CategoryGlyph(string category) => category switch
    {
        "Browsers" => "",
        "Gaming" => "",
        "Chat" => "",
        "Media" => "",
        "Monitor" => "",
        "Tools" => "",
        "Dev" => "",
        "Runtimes" => "",
        "Creative" => "",
        _ => "",
    };

    public ObservableCollection<CatalogTab> Tabs { get; }
    public ObservableCollection<CatalogRow> Visible { get; } = new();

    public AsyncRelayCommand InstallCommand { get; }
    public AsyncRelayCommand RefreshCommand { get; }
    public AsyncRelayCommand CheckUpgradesCommand { get; }
    public AsyncRelayCommand UpgradeAllCommand { get; }
    public RelayCommand CancelCommand { get; }
    public RelayCommand GetWingetCommand { get; }
    public RelayCommand ClearSelectionCommand { get; }

    public CatalogTab SelectedTab
    {
        get => _selectedTab;
        set
        {
            if (value is not null && SetProperty(ref _selectedTab, value))
                ApplyFilter();
        }
    }

    public string SearchText
    {
        get => _search;
        set
        {
            if (SetProperty(ref _search, value ?? string.Empty))
                ApplyFilter();
        }
    }

    public bool HasWinget { get => _hasWinget; private set { if (SetProperty(ref _hasWinget, value)) OnPropertyChanged(nameof(NoWinget)); } }
    public bool NoWinget => !_hasWinget;
    public bool LoadingInstalled { get => _loadingInstalled; private set => SetProperty(ref _loadingInstalled, value); }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                InstallCommand.NotifyCanExecuteChanged();
                RefreshCommand.NotifyCanExecuteChanged();
                CheckUpgradesCommand.NotifyCanExecuteChanged();
                UpgradeAllCommand.NotifyCanExecuteChanged();
                CancelCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public string UpgradeInfo { get => _upgradeInfo; private set { if (SetProperty(ref _upgradeInfo, value)) OnPropertyChanged(nameof(HasUpgradeInfo)); } }
    public bool HasUpgradeInfo => _upgradeInfo.Length > 0;

    public int SelectedCount => _all.Count(r => r.IsChecked && !r.Installed);
    public string SelectedText => T("Catalog.Selected", SelectedCount);

    // ------------------------------------------------------------ panel de progreso

    public string Title { get => _title; private set => SetProperty(ref _title, value); }
    public string Step { get => _step; private set => SetProperty(ref _step, value); }
    public string LastLine { get => _lastLine; private set => SetProperty(ref _lastLine, value); }
    public double Percent { get => _percent; private set => SetProperty(ref _percent, value); }
    public bool IsIndeterminate { get => _indeterminate; private set => SetProperty(ref _indeterminate, value); }
    public string PercentText => _indeterminate ? string.Empty : $"{_percent:0}%";
    public string ElapsedText => T("Repair.Elapsed", (DateTime.Now - _startedAt).ToString(@"m\:ss"));
    public bool ShowNoLiveHint => IsBusy && _indeterminate && _lastLine.Length == 0 && (DateTime.Now - _startedAt).TotalSeconds > 10;

    private void RaiseSelection()
    {
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(SelectedText));
        InstallCommand.NotifyCanExecuteChanged();
    }

    private void ApplyFilter()
    {
        var text = _search.Trim();
        var rows = _all.Where(r =>
            (_selectedTab.Key == "All" || r.App.Category == _selectedTab.Key)
            && (text.Length == 0
                || r.Name.Contains(text, StringComparison.CurrentCultureIgnoreCase)
                || r.Description.Contains(text, StringComparison.CurrentCultureIgnoreCase)
                || r.Id.Contains(text, StringComparison.OrdinalIgnoreCase)));

        Visible.Clear();
        foreach (var row in rows)
            Visible.Add(row);
    }

    // ------------------------------------------------------------ carga inicial

    /// <summary>La primera vez que se abre la pantalla: comprueba que winget existe y marca lo que ya está instalado.</summary>
    public async Task EnsureLoadedAsync()
    {
        if (_checkedWinget)
            return;

        _checkedWinget = true;
        HasWinget = await Task.Run(WingetService.IsAvailable);
        if (HasWinget)
            await LoadInstalledAsync();
    }

    private async Task LoadInstalledAsync()
    {
        LoadingInstalled = true;
        RefreshCommand.NotifyCanExecuteChanged();
        Status = T("Catalog.ReadingInstalled");
        try
        {
            var installed = await Task.Run(() => WingetService.InstalledAmong(_all.Select(r => r.App)));
            foreach (var row in _all)
                row.Installed = installed.Contains(row.Id);

            Status = T("Catalog.InstalledCount", installed.Count, _all.Count);
        }
        catch (Exception ex)
        {
            Status = ex.Message;
        }
        finally
        {
            LoadingInstalled = false;
            RefreshCommand.NotifyCanExecuteChanged();
            RaiseSelection();
        }
    }

    // ------------------------------------------------------------ instalar

    private void BeginRun(string title)
    {
        _cts = new CancellationTokenSource();
        _startedAt = DateTime.Now;
        _clock.Start();
        Title = title;
        Step = T("Repair.Starting");
        LastLine = string.Empty;
        Percent = 0;
        IsIndeterminate = true;
        OnPropertyChanged(nameof(PercentText));
        IsBusy = true;
    }

    private void EndRun()
    {
        _clock.Stop();
        _cts?.Dispose();
        _cts = null;
        IsBusy = false;
        OnPropertyChanged(nameof(ShowNoLiveHint));
    }

    private void OnLine(string rawLine, string step)
    {
        // winget dibuja su barra con bloques (█▒); se quitan para dejar solo el texto y los números.
        var line = Regex.Replace(rawLine, "[█▒░▓■□▪]+", string.Empty).Trim();
        if (line.Length == 0 && PercentPattern.IsMatch(rawLine) == false)
            return;

        Step = step;
        LastLine = line;
        var match = PercentPattern.Match(line);
        if (match.Success && int.TryParse(match.Groups[1].Value, out var value) && value is > 0 and <= 100)
        {
            Percent = value;
            IsIndeterminate = false;
            OnPropertyChanged(nameof(PercentText));
        }
    }

    private async Task InstallSelectedAsync()
    {
        var queue = _all.Where(r => r.IsChecked && !r.Installed).ToList();
        if (queue.Count == 0)
            return;

        var list = string.Join("\n", queue.Select(r => "• " + r.Name));
        if (Dialogs.Show(T("Catalog.InstallConfirm", queue.Count, list), T("Common.ConfirmTitle"), MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        foreach (var row in queue)
            row.Waiting();

        BeginRun(T("Catalog.Installing"));
        var done = 0;
        var failed = 0;
        try
        {
            for (var i = 0; i < queue.Count; i++)
            {
                var row = queue[i];
                var step = T("Catalog.StepOf", i + 1, queue.Count, row.Name);
                Title = row.Name;
                Step = step;
                LastLine = string.Empty;
                Percent = 0;
                IsIndeterminate = true;
                row.Working();

                // La salida llega desde otro hilo: se reenvía al hilo de la interfaz.
                var dispatcher = Application.Current.Dispatcher;
                var result = await WingetService.InstallAsync(row.Id,
                    line => dispatcher.BeginInvoke(() => OnLine(line, step)), _cts!.Token);

                if (result.Success)
                {
                    row.Installed = true;
                    row.Done();
                    done++;
                    ChangeLog.Info(T("Log.CatalogInstalled", row.Name));
                }
                else
                {
                    row.Failed(result.ExitCode);
                    failed++;
                    ChangeLog.Error(T("Log.CatalogFailed", row.Name, result.ExitCode));
                }
            }

            Status = failed == 0 ? T("Catalog.AllInstalled", done) : T("Catalog.SomeInstalled", done, failed);
        }
        catch (OperationCanceledException)
        {
            foreach (var row in queue.Where(r => !r.Installed && r.HasState))
                row.Cancelled();

            Status = T("Catalog.CancelledStatus");
        }
        finally
        {
            EndRun();
            RaiseSelection();
        }
    }

    // ------------------------------------------------------------ actualizar todo

    private async Task CheckUpgradesAsync()
    {
        IsBusy = true;
        UpgradeInfo = T("Catalog.CheckingUpgrades");
        try
        {
            var (count, _) = await Task.Run(WingetService.CountUpgrades);
            UpgradeInfo = count == 0 ? T("Catalog.NoUpgrades") : T("Catalog.UpgradesAvailable", count);
        }
        catch (Exception ex)
        {
            UpgradeInfo = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task UpgradeAllAsync()
    {
        if (Dialogs.Show(T("Catalog.UpgradeConfirm"), T("Common.ConfirmTitle"), MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        BeginRun(T("Catalog.UpgradingAll"));
        try
        {
            var dispatcher = Application.Current.Dispatcher;
            var step = T("Catalog.UpgradingAll");
            var result = await WingetService.UpgradeAllAsync(line => dispatcher.BeginInvoke(() => OnLine(line, step)), _cts!.Token);
            UpgradeInfo = string.Empty;
            Status = result.Success ? T("Catalog.UpgradeDone") : T("Catalog.UpgradePartial", result.ExitCode);
            ChangeLog.Info(T("Log.CatalogUpgradeAll", result.ExitCode));
            await LoadInstalledAsync();
        }
        catch (OperationCanceledException)
        {
            Status = T("Catalog.CancelledStatus");
        }
        finally
        {
            EndRun();
        }
    }
}
