using WinForge.Views;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.Input;
using WinForge.Core.Cleanup;
using WinForge.Core.Common;
using WinForge.Core.Memory;

namespace WinForge.ViewModels;

public sealed class CleanItem : LocalizedObject
{
    private static readonly Brush GoodBrush = Frozen(Color.FromRgb(0x34, 0xD3, 0x99));
    private static readonly Brush WarnBrush = Frozen(Color.FromRgb(0xF5, 0xA5, 0x24));
    private static readonly Brush MutedBrush = Frozen(Color.FromRgb(0x9A, 0x9A, 0xA8));

    private static Brush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private bool _isSelected;
    private ScanResult? _scan;
    private bool _isScanning;
    private CleanReport? _report;

    public CleanItem(CleanCategory category, Action selectionChanged)
    {
        Category = category;
        _isSelected = category.Recommended;
        SelectionChanged = selectionChanged;
    }

    public CleanCategory Category { get; }
    public Action SelectionChanged { get; }
    public string Name => T(Category.NameKey);
    public string Description => T(Category.DescriptionKey);
    public bool Recommended => Category.Recommended;

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value))
                SelectionChanged();
        }
    }

    public ScanResult? Scan
    {
        get => _scan;
        set
        {
            if (SetProperty(ref _scan, value))
            {
                OnPropertyChanged(nameof(SizeText));
                OnPropertyChanged(nameof(ScanNote));
                OnPropertyChanged(nameof(HasScanNote));
                SelectionChanged();
            }
        }
    }

    public bool IsScanning
    {
        get => _isScanning;
        set
        {
            if (SetProperty(ref _isScanning, value))
                OnPropertyChanged(nameof(SizeText));
        }
    }

    public long Bytes => _scan?.Bytes ?? 0;

    public string SizeText => _isScanning ? "…" : _scan is null ? "—" : $"{ByteFormat.Format((ulong)_scan.Bytes)}";

    /// <summary>Aviso del análisis cuando 0 B tiene una explicación (no hay carpeta, o solo hay archivos recientes).</summary>
    public string ScanNote
    {
        get
        {
            if (_scan is null || Category.IsRecycleBin)
                return string.Empty;

            if (_scan.FoldersFound == 0)
                return T("Clean.Note.NoFolder");

            return _scan.Files == 0 && _scan.RecentSkipped > 0 ? T("Clean.Note.OnlyRecent", _scan.RecentSkipped) : string.Empty;
        }
    }

    public bool HasScanNote => ScanNote.Length > 0;

    // ------------------------------------------------------------ resultado de limpiar

    public CleanReport? Report
    {
        get => _report;
        set
        {
            if (SetProperty(ref _report, value))
            {
                OnPropertyChanged(nameof(HasResult));
                OnPropertyChanged(nameof(ResultText));
                OnPropertyChanged(nameof(ResultBrush));
            }
        }
    }

    public bool HasResult => _report is not null;

    /// <summary>Qué pasó al limpiar esta categoría, sin dejar dudas: cuánto se liberó y, si algo no se borró, cuántos archivos y por qué.</summary>
    public string ResultText
    {
        get
        {
            if (_report is not { } r)
                return string.Empty;

            var lines = new List<string>();
            if (r.FoldersFound == 0)
                lines.Add(T("Clean.Result.NoFolder"));
            else if (r.Deleted == 0 && r.Failed == 0)
                lines.Add(T("Clean.Result.Empty"));
            else
                lines.Add(T("Clean.Result.Freed", ByteFormat.Format((ulong)r.Freed), r.Deleted));

            if (r.Failed > 0)
                lines.Add(T("Clean.Result.Failed", r.Failed, ReasonText(r)));

            if (r.RecentSkipped > 0)
                lines.Add(T("Clean.Result.Recent", r.RecentSkipped));

            return string.Join("  ·  ", lines);
        }
    }

    private string ReasonText(CleanReport report) => report.MainReason switch
    {
        BlockReason.InUse => T(Category.Id == "BrowserCache" ? "Clean.Reason.InUseBrowser" : "Clean.Reason.InUse"),
        BlockReason.AccessDenied => T("Clean.Reason.Denied"),
        _ => T("Clean.Reason.Other"),
    };

    public Brush ResultBrush => _report is { } r
        ? r.Failed > 0 || (r.Deleted == 0 && r.FoldersFound == 0) ? WarnBrush : r.Deleted > 0 ? GoodBrush : MutedBrush
        : MutedBrush;
}

/// <summary>Vista "Limpieza rápida": archivos temporales y cachés que se regeneran solos. Para ver qué ocupa más espacio hay un analizador aparte.</summary>
public sealed class CleanerViewModel : LocalizedObject
{
    private bool _busy;
    private string _status = string.Empty;

    public CleanerViewModel()
    {
        foreach (var category in DiskCleaner.Categories)
            Items.Add(new CleanItem(category, UpdateTotals));

        ScanCommand = new AsyncRelayCommand(() => ScanAsync(), () => !IsBusy);
        CleanCommand = new AsyncRelayCommand(CleanAsync, () => !IsBusy && SelectedBytes > 0);
        OpenAnalyzerCommand = new RelayCommand(() => Navigator.Go?.Invoke("DiskAnalyzer"));
    }

    public ObservableCollection<CleanItem> Items { get; } = new();

    public AsyncRelayCommand ScanCommand { get; }
    public AsyncRelayCommand CleanCommand { get; }
    public RelayCommand OpenAnalyzerCommand { get; }

    /// <summary>
    /// Aviso cuando la app corre con una cuenta de administrador distinta de la del usuario de la sesión: así se explica por qué
    /// (y sobre qué carpetas) se limpia, en vez de dejar al usuario con un "0 B" sin explicación.
    /// </summary>
    public string ProfileNote => UserFolders.SessionUser is { } sessionUser
        ? T("Clean.ProfileNote", UserFolders.ProcessUser, sessionUser)
        : string.Empty;

    public bool HasProfileNote => ProfileNote.Length > 0;

    public bool IsBusy
    {
        get => _busy;
        private set
        {
            if (SetProperty(ref _busy, value))
            {
                ScanCommand.NotifyCanExecuteChanged();
                CleanCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public string StatusText { get => _status; private set => SetProperty(ref _status, value); }

    public long SelectedBytes => Items.Where(i => i.IsSelected).Sum(i => i.Bytes);
    public string SelectedText => T("Clean.Selected", ByteFormat.Format((ulong)SelectedBytes));

    private void UpdateTotals()
    {
        OnPropertyChanged(nameof(SelectedBytes));
        OnPropertyChanged(nameof(SelectedText));
        CleanCommand.NotifyCanExecuteChanged();
    }

    public async Task ScanAsync(bool clearReports = true)
    {
        IsBusy = true;
        StatusText = T("Clean.Scanning");
        try
        {
            foreach (var item in Items)
            {
                item.IsScanning = true;
                if (clearReports)
                    item.Report = null;
            }

            await Task.WhenAll(Items.Select(async item =>
            {
                try
                {
                    item.Scan = await DiskCleaner.ScanAsync(item.Category, CancellationToken.None);
                }
                finally
                {
                    item.IsScanning = false;
                }
            }));

            StatusText = T("Clean.ScanDone", ByteFormat.Format((ulong)Items.Sum(i => i.Bytes)));
        }
        catch (Exception ex)
        {
            StatusText = ex.Message;
        }
        finally
        {
            IsBusy = false;
            UpdateTotals();
        }
    }

    private async Task CleanAsync()
    {
        var selected = Items.Where(i => i.IsSelected).ToList();
        var answer = Dialogs.Show(T("Clean.Confirm", ByteFormat.Format((ulong)SelectedBytes), selected.Count),
            T("Common.ConfirmTitle"), MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
            return;

        IsBusy = true;
        long freed = 0;
        var failed = 0;
        try
        {
            foreach (var item in selected)
            {
                StatusText = $"{T("Clean.Cleaning")} {item.Name}";
                var report = await DiskCleaner.CleanAsync(item.Category, CancellationToken.None);
                item.Report = report;
                freed += report.Freed;
                failed += report.Failed;

                // Cada categoría deja su línea en el registro, con el detalle de lo que no se pudo borrar.
                ChangeLog.Info(T("Log.CleanedCategory", item.Name, ByteFormat.Format((ulong)report.Freed), report.Deleted, report.Failed, report.RecentSkipped, report.Folders));
            }

            ChangeLog.Info(T("Log.Cleaned", ByteFormat.Format((ulong)freed)));
        }
        catch (Exception ex)
        {
            StatusText = ex.Message;
            ChangeLog.Error(ex.Message);
        }
        finally
        {
            IsBusy = false;
        }

        await ScanAsync(clearReports: false);
        StatusText = failed > 0
            ? T("Clean.DonePartial", ByteFormat.Format((ulong)freed), failed)
            : T("Clean.Done", ByteFormat.Format((ulong)freed));
    }
}
