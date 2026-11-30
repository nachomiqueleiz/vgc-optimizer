using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using WinForge.Core.Cleanup;
using WinForge.Core.Common;
using WinForge.Core.Disk;
using WinForge.Views;

namespace WinForge.ViewModels;

/// <summary>
/// Analizador de disco tipo TreeSize: árbol de carpetas con tamaños, mapa visual, tipos de archivo, archivos grandes y
/// antiguos con filtros, duplicados y sugerencias de limpieza. Todo se puede enviar a la papelera desde aquí (nunca se
/// borra directamente) y las rutas del sistema están protegidas.
/// </summary>
public sealed class DiskAnalyzerViewModel : LocalizedObject
{
    private const int MaxChildrenShown = 500;
    private const int MaxFilesShown = 300;
    private const int MaxTreemapTiles = 160;

    private readonly HashSet<string> _expanded = new(StringComparer.OrdinalIgnoreCase);
    private DiskScan? _scan;
    private CancellationTokenSource? _cts;

    private ScanTarget? _target;
    private bool _isScanning;
    private string _progressText = string.Empty;
    private string _status = string.Empty;
    private DiskTab _tab;

    public DiskAnalyzerViewModel()
    {
        BuildTargets();
        _target = Targets.FirstOrDefault();

        Tabs = new ObservableCollection<DiskTab>
        {
            new("Overview", ""), new("Folders", ""), new("Map", ""),
            new("Types", ""), new("Files", ""), new("Duplicates", ""),
        };
        _tab = Tabs[0];

        SizeFilters = new[] { 1L, 10, 50, 100, 500, 1000 }
            .Select(mb => new FilterOption<long>(mb * 1024 * 1024, () => mb >= 1000 ? "≥ 1 GB" : $"≥ {mb} MB")).ToList();
        AgeFilters = new List<FilterOption<int>>
        {
            new(0, () => T("Disk.Age.Any")), new(180, () => T("Disk.Age.Over6m")), new(365, () => T("Disk.Age.Over1y")), new(730, () => T("Disk.Age.Over2y")),
        };
        var categoryFilters = new List<FilterOption<FileCategory?>> { new(null, () => T("Disk.Cat.All")) };
        foreach (var category in Enum.GetValues<FileCategory>())
            categoryFilters.Add(new FilterOption<FileCategory?>(category, () => T($"Disk.Cat.{category}")));
        CategoryFilters = categoryFilters;

        DuplicateSizeFilters = new[] { 1L, 10, 50, 100 }.Select(mb => new FilterOption<long>(mb * 1024 * 1024, () => $"≥ {mb} MB")).ToList();
        KeepRules = new List<FilterOption<int>>
        {
            new(0, () => T("Disk.Dup.KeepOldest")), new(1, () => T("Disk.Dup.KeepNewest")), new(2, () => T("Disk.Dup.KeepShortest")),
        };

        _sizeFilter = SizeFilters[1];
        _ageFilter = AgeFilters[0];
        _categoryFilter = CategoryFilters[0];
        _dupSizeFilter = DuplicateSizeFilters[0];
        _keepRule = KeepRules[0];

        ScanCommand = new AsyncRelayCommand(ScanAsync, () => !IsScanning && SelectedTarget is not null);
        CancelCommand = new RelayCommand(() => _cts?.Cancel(), () => IsScanning);
        BrowseCommand = new RelayCommand(Browse, () => !IsScanning);

        OpenLocationCommand = new RelayCommand(OpenSelectedLocation, () => SelectedRow is not null);
        CopyPathCommand = new RelayCommand(() => Clipboard.SetText(SelectedRow!.Path), () => SelectedRow is not null);
        RecycleRowCommand = new AsyncRelayCommand(RecycleSelectedRowAsync, () => SelectedRow?.CanRecycle == true && !IsBusy);
        ScanThisCommand = new RelayCommand(ScanSelectedFolder, () => SelectedRow?.Node is not null && !IsScanning);
        ShowInMapCommand = new RelayCommand(() => ShowInMap(SelectedRow!.Node ?? SelectedRow.File?.Parent ?? SelectedRow.SmallParent!), () => SelectedRow is not null);
        ExportCommand = new RelayCommand(Export, () => _scan is not null);

        TreemapBackCommand = new RelayCommand(() => { if (_treemapNode?.Parent is { } parent) ShowInMap(parent, switchTab: false, drill: false); }, () => _treemapNode?.Parent is not null);
        TreemapRootCommand = new RelayCommand(() => { if (_scan is not null) ShowInMap(_scan.Root, switchTab: false, drill: false); }, () => _treemapNode?.Parent is not null);
        TreemapClickCommand = new RelayCommand<object?>(OnTreemapClick);

        SelectAllFilesCommand = new RelayCommand(() => SetFileSelection(true));
        SelectNoFilesCommand = new RelayCommand(() => SetFileSelection(false));
        RecycleFilesCommand = new AsyncRelayCommand(RecycleSelectedFilesAsync, () => SelectedFilesBytes > 0 && !IsBusy);

        FindDuplicatesCommand = new AsyncRelayCommand(FindDuplicatesAsync, () => _scan is not null && !IsFindingDuplicates);
        CancelDuplicatesCommand = new RelayCommand(() => _dupCts?.Cancel(), () => IsFindingDuplicates);
        MarkDuplicatesCommand = new RelayCommand(MarkDuplicates, () => DuplicateGroups.Count > 0);
        UnmarkDuplicatesCommand = new RelayCommand(() => SetDuplicateSelection(_ => false), () => DuplicateGroups.Count > 0);
        RecycleDuplicatesCommand = new AsyncRelayCommand(RecycleSelectedDuplicatesAsync, () => SelectedDuplicateBytes > 0 && !IsBusy);
    }

    // ================================================================ objetivos

    public ObservableCollection<ScanTarget> Targets { get; } = new();
    public ObservableCollection<DiskTab> Tabs { get; }

    public ScanTarget? SelectedTarget
    {
        get => _target;
        set
        {
            if (SetProperty(ref _target, value))
                ScanCommand.NotifyCanExecuteChanged();
        }
    }

    private void BuildTargets()
    {
        foreach (var drive in DriveInfo.GetDrives().Where(d => d.IsReady && d.DriveType is DriveType.Fixed or DriveType.Removable))
        {
            var label = string.IsNullOrWhiteSpace(drive.VolumeLabel) ? drive.Name : $"{drive.Name}  ({drive.VolumeLabel})";
            Targets.Add(new ScanTarget { Path = drive.RootDirectory.FullName, Label = label });
        }

        foreach (var (folder, key) in new[]
                 {
                     (Environment.SpecialFolder.UserProfile, "Disk.Target.User"), (Environment.SpecialFolder.DesktopDirectory, "Disk.Target.Desktop"),
                     (Environment.SpecialFolder.MyDocuments, "Disk.Target.Documents"), (Environment.SpecialFolder.MyVideos, "Disk.Target.Videos"),
                     (Environment.SpecialFolder.MyPictures, "Disk.Target.Pictures"), (Environment.SpecialFolder.LocalApplicationData, "Disk.Target.AppData"),
                 })
        {
            var path = Environment.GetFolderPath(folder);
            if (path.Length > 0 && Directory.Exists(path))
                Targets.Add(new ScanTarget { Path = path, Label = $"{T(key)}  ({path})" });
        }

        var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        if (Directory.Exists(downloads))
            Targets.Add(new ScanTarget { Path = downloads, Label = $"{T("Disk.Target.Downloads")}  ({downloads})" });
    }

    private void Browse()
    {
        var dialog = new OpenFolderDialog { Title = T("Disk.Browse.Title") };
        if (dialog.ShowDialog() != true)
            return;

        var target = Targets.FirstOrDefault(t => t.Path.TrimEnd('\\').Equals(dialog.FolderName.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
        if (target is null)
        {
            target = new ScanTarget { Path = dialog.FolderName, Label = dialog.FolderName };
            Targets.Add(target);
        }

        SelectedTarget = target;
    }

    // ================================================================== estado

    public DiskTab SelectedTab
    {
        get => _tab;
        set
        {
            if (value is not null && SetProperty(ref _tab, value))
            {
                OnPropertyChanged(nameof(ShowOverview));
                OnPropertyChanged(nameof(ShowFolders));
                OnPropertyChanged(nameof(ShowMap));
                OnPropertyChanged(nameof(ShowTypes));
                OnPropertyChanged(nameof(ShowFiles));
                OnPropertyChanged(nameof(ShowDuplicates));
            }
        }
    }

    public bool ShowOverview => HasResult && _tab.Key == "Overview";
    public bool ShowFolders => HasResult && _tab.Key == "Folders";
    public bool ShowMap => HasResult && _tab.Key == "Map";
    public bool ShowTypes => HasResult && _tab.Key == "Types";
    public bool ShowFiles => HasResult && _tab.Key == "Files";
    public bool ShowDuplicates => HasResult && _tab.Key == "Duplicates";

    public bool HasResult => _scan is not null;
    public bool NoResult => _scan is null && !IsScanning;
    public bool IsBusy => IsScanning || _recycling;
    private bool _recycling;

    public bool IsScanning
    {
        get => _isScanning;
        private set
        {
            if (SetProperty(ref _isScanning, value))
            {
                ScanCommand.NotifyCanExecuteChanged();
                CancelCommand.NotifyCanExecuteChanged();
                BrowseCommand.NotifyCanExecuteChanged();
                OnPropertyChanged(nameof(NoResult));
                OnPropertyChanged(nameof(IsBusy));
            }
        }
    }

    public string ProgressText { get => _progressText; private set => SetProperty(ref _progressText, value); }
    public string StatusText { get => _status; private set => SetProperty(ref _status, value); }

    public AsyncRelayCommand ScanCommand { get; }
    public RelayCommand CancelCommand { get; }
    public RelayCommand BrowseCommand { get; }
    public RelayCommand ExportCommand { get; }

    // ================================================================== análisis

    private async Task ScanAsync()
    {
        if (SelectedTarget is null)
            return;

        IsScanning = true;
        StatusText = string.Empty;
        ProgressText = T("Disk.Scanning");
        _cts = new CancellationTokenSource();

        try
        {
            var progress = new Progress<ScanProgress>(p => ProgressText = T("Disk.Progress",
                p.Files, DiskFormat.Size(p.Bytes), (int)p.Elapsed.TotalSeconds, Shorten(p.CurrentPath)));

            var scan = await DiskScanner.ScanAsync(SelectedTarget.Path, progress, _cts.Token);

            _scan = scan;
            _expanded.Clear();
            _expanded.Add(scan.Root.FullPath);
            DuplicateGroups.Clear();
            DuplicatesSearched = false;
            LoadResult();

            SelectedTab = Tabs[0];
            ProgressText = string.Empty;
            StatusText = T("Disk.ScanDone", scan.TotalFiles, DiskFormat.Size(scan.TotalSize), scan.Duration.TotalSeconds);
            ChangeLog.Info(T("Log.DiskScanned", SelectedTarget.Path, DiskFormat.Size(scan.TotalSize)));
        }
        catch (OperationCanceledException)
        {
            ProgressText = string.Empty;
            StatusText = T("Disk.ScanCancelled");
        }
        catch (Exception ex)
        {
            ProgressText = string.Empty;
            StatusText = ex.Message;
            ChangeLog.Error(ex.Message);
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
            IsScanning = false;
            OnPropertyChanged(nameof(HasResult));
            OnPropertyChanged(nameof(NoResult));
            NotifyTabs();
            ExportCommand.NotifyCanExecuteChanged();
            FindDuplicatesCommand.NotifyCanExecuteChanged();
        }
    }

    private void ScanSelectedFolder()
    {
        if (SelectedRow?.Node is not { } node)
            return;

        var target = new ScanTarget { Path = node.FullPath, Label = node.FullPath };
        Targets.Add(target);
        SelectedTarget = target;
        _ = ScanAsync();
    }

    private static string Shorten(string path) => path.Length <= 70 ? path : "…" + path[^68..];

    private void NotifyTabs()
    {
        foreach (var name in new[] { nameof(ShowOverview), nameof(ShowFolders), nameof(ShowMap), nameof(ShowTypes), nameof(ShowFiles), nameof(ShowDuplicates) })
            OnPropertyChanged(name);
    }

    /// <summary>Construye todas las pestañas a partir del último análisis.</summary>
    private void LoadResult()
    {
        RebuildRows();
        BuildOverview();
        BuildTypes();
        RefreshFiles();
        ShowInMap(_scan!.Root, switchTab: false);
    }

    /// <summary>Tras enviar algo a la papelera: se recalculan las vistas con el árbol ya corregido (sin volver a analizar el disco).</summary>
    private void RefreshAfterChange()
    {
        RebuildRows();
        BuildOverview();
        RefreshFiles();
        RebuildTreemap();

        foreach (var group in DuplicateGroups.ToList())
        {
            foreach (var row in group.Files.Where(r => r.File.Deleted).ToList())
                group.Files.Remove(row);

            if (group.Files.Count < 2)
                DuplicateGroups.Remove(group);
        }

        UpdateDuplicateSelection();
        OnPropertyChanged(nameof(DuplicateSummary));
    }

    // ================================================================ resumen

    public ObservableCollection<TopFolderRow> TopFolders { get; } = new();
    public ObservableCollection<SuggestionRow> Suggestions { get; } = new();

    public double DrivePercent { get; private set; }
    public string DriveText { get; private set; } = string.Empty;
    public string ScannedText { get; private set; } = string.Empty;
    public string UnscannedText { get; private set; } = string.Empty;

    private void BuildOverview()
    {
        TopFolders.Clear();
        Suggestions.Clear();
        if (_scan is null)
            return;

        var root = _scan.Root;

        // Estado de la unidad
        DriveText = string.Empty;
        UnscannedText = string.Empty;
        DrivePercent = 0;
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(root.FullPath)!);
            var used = drive.TotalSize - drive.AvailableFreeSpace;
            DrivePercent = drive.TotalSize > 0 ? used * 100.0 / drive.TotalSize : 0;
            DriveText = T("Disk.DriveText", drive.Name, DiskFormat.Size(used), DiskFormat.Size(drive.TotalSize), DiskFormat.Size(drive.AvailableFreeSpace));

            // Si se analizó la unidad entera, lo que falta hasta el espacio usado son archivos del sistema protegidos.
            if (string.Equals(root.FullPath, drive.RootDirectory.FullName, StringComparison.OrdinalIgnoreCase) && used - root.Allocated > 512L * 1024 * 1024)
                UnscannedText = T("Disk.Unscanned", DiskFormat.Size(used - root.Allocated));
        }
        catch (Exception ex) when (ex is IOException or ArgumentException)
        {
            // Carpeta en una ruta de red o desmontada: se omite el medidor de la unidad.
        }

        ScannedText = T("Disk.ScannedText", root.FileCount, root.DirCount, DiskFormat.Size(root.Size), DiskFormat.Size(root.Allocated), _scan.ErrorCount);

        foreach (var child in root.Children.Take(8))
            TopFolders.Add(new TopFolderRow(child, root.Size, node => ShowInMap(node)));

        BuildSuggestions();
        OnPropertyChanged(nameof(DrivePercent));
        OnPropertyChanged(nameof(DriveText));
        OnPropertyChanged(nameof(UnscannedText));
        OnPropertyChanged(nameof(ScannedText));
        OnPropertyChanged(nameof(HasUnscanned));
    }

    public bool HasUnscanned => UnscannedText.Length > 0;

    private void BuildSuggestions()
    {
        Suggestions.Clear();
        if (_scan is null)
            return;

        var big = _scan.LiveBigFiles.ToList();

        // 1) Archivos grandes que no se tocan desde hace más de un año.
        var cutoff = DateTime.Now.AddDays(-365);
        var old = big.Where(f => f.Size >= 100L * 1024 * 1024 && f.LastWrite < cutoff).ToList();
        if (old.Count > 0)
        {
            Suggestions.Add(new SuggestionRow("Disk.Sug.Old.Title", "Disk.Sug.Old.Detail", new object[] { old.Count }, old.Sum(f => f.Size), "Disk.Sug.Review",
                () => ApplyFilterAndShowFiles(100, 365, null)));
        }

        // 2) Descargas
        var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        var downloadsNode = FindNode(_scan.Root, downloads);
        if (downloadsNode is { Size: > 300L * 1024 * 1024 })
        {
            Suggestions.Add(new SuggestionRow("Disk.Sug.Downloads.Title", "Disk.Sug.Downloads.Detail", new object[] { downloadsNode.FileCount }, downloadsNode.Size, "Disk.Sug.Open",
                () => ShowInMap(downloadsNode)));
        }

        // 3) Instaladores y imágenes de disco (.iso, .msi, setups…) que normalmente ya no hacen falta.
        var installers = big.Where(f => f.Category == FileCategory.DiskImage || (f.Category == FileCategory.Program && f.Extension.Equals(".msi", StringComparison.OrdinalIgnoreCase))).ToList();
        if (installers.Sum(f => f.Size) > 500L * 1024 * 1024)
        {
            Suggestions.Add(new SuggestionRow("Disk.Sug.Installers.Title", "Disk.Sug.Installers.Detail", new object[] { installers.Count }, installers.Sum(f => f.Size), "Disk.Sug.Review",
                () => ApplyFilterAndShowFiles(1, 0, FileCategory.DiskImage)));
        }

        // 4) Hibernación
        var hiber = big.FirstOrDefault(f => f.Name.Equals("hiberfil.sys", StringComparison.OrdinalIgnoreCase));
        if (hiber is not null)
        {
            Suggestions.Add(new SuggestionRow("Disk.Sug.Hibernate.Title", "Disk.Sug.Hibernate.Detail", Array.Empty<object>(), hiber.Size, "Disk.Sug.GoTweaks",
                () => Navigator.Go?.Invoke("Tweaks")));
        }

        // 5) Windows.old
        var windowsOld = _scan.Root.Children.FirstOrDefault(c => c.Name.Equals("Windows.old", StringComparison.OrdinalIgnoreCase));
        if (windowsOld is { Size: > 1024L * 1024 * 1024 })
        {
            Suggestions.Add(new SuggestionRow("Disk.Sug.WindowsOld.Title", "Disk.Sug.WindowsOld.Detail", Array.Empty<object>(), windowsOld.Size, "Disk.Sug.OpenCleanmgr",
                () => Process.Start(new ProcessStartInfo("cleanmgr.exe") { UseShellExecute = true })));
        }

        // 6) Temporales y cachés (cantidad exacta en la limpieza rápida)
        Suggestions.Add(new SuggestionRow("Disk.Sug.Temp.Title", "Disk.Sug.Temp.Detail", Array.Empty<object>(), 0, "Disk.Sug.GoCleaner",
            () => Navigator.Go?.Invoke("Cleaner")));

        // 7) Duplicados: el análisis aún no se ha hecho o ya hay resultado
        if (DuplicatesSearched && DuplicateGroups.Count > 0)
        {
            Suggestions.Add(new SuggestionRow("Disk.Sug.Dup.Title", "Disk.Sug.Dup.Detail", new object[] { DuplicateGroups.Count },
                DuplicateGroups.Sum(g => g.Group.Wasted), "Disk.Sug.Review", () => SelectTab("Duplicates")));
        }
        else if (!DuplicatesSearched)
        {
            Suggestions.Add(new SuggestionRow("Disk.Sug.DupSearch.Title", "Disk.Sug.DupSearch.Detail", Array.Empty<object>(), 0, "Disk.Sug.Search",
                () => SelectTab("Duplicates")));
        }
    }

    private static DirNode? FindNode(DirNode root, string path)
    {
        if (root.FullPath.Equals(path, StringComparison.OrdinalIgnoreCase))
            return root;

        if (!path.StartsWith(root.FullPath.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
            return null;

        foreach (var child in root.Children)
        {
            var found = FindNode(child, path);
            if (found is not null)
                return found;
        }

        return null;
    }

    private void SelectTab(string key) => SelectedTab = Tabs.First(t => t.Key == key);

    // ============================================================ árbol de carpetas

    public ObservableCollection<TreeRow> Rows { get; } = new();

    private TreeRow? _selectedRow;

    public RelayCommand OpenLocationCommand { get; }
    public RelayCommand CopyPathCommand { get; }
    public AsyncRelayCommand RecycleRowCommand { get; }
    public RelayCommand ScanThisCommand { get; }
    public RelayCommand ShowInMapCommand { get; }

    public TreeRow? SelectedRow
    {
        get => _selectedRow;
        set
        {
            if (SetProperty(ref _selectedRow, value))
            {
                OpenLocationCommand.NotifyCanExecuteChanged();
                CopyPathCommand.NotifyCanExecuteChanged();
                RecycleRowCommand.NotifyCanExecuteChanged();
                ScanThisCommand.NotifyCanExecuteChanged();
                ShowInMapCommand.NotifyCanExecuteChanged();
            }
        }
    }

    private List<TreeRow> ChildrenOf(TreeRow parent)
    {
        var node = parent.Node!;
        var depth = parent.Depth + 1;
        var entries = new List<(long Size, TreeRow Row)>();

        foreach (var directory in node.Children)
            entries.Add((directory.Size, new TreeRow(this, depth, directory, null, null, node.Size)));

        foreach (var file in node.BigFiles)
            entries.Add((file.Size, new TreeRow(this, depth, null, file, null, node.Size)));

        if (node.SmallCount > 0)
            entries.Add((node.SmallSize, new TreeRow(this, depth, null, null, node, node.Size)));

        return entries.OrderByDescending(e => e.Size).Take(MaxChildrenShown).Select(e => e.Row).ToList();
    }

    private void RebuildRows()
    {
        var selectedPath = SelectedRow?.Path;
        Rows.Clear();
        if (_scan is null)
            return;

        var root = new TreeRow(this, 0, _scan.Root, null, null, _scan.Root.Size) { IsExpanded = true };
        Rows.Add(root);
        InsertChildren(root, 1);

        SelectedRow = selectedPath is null ? null : Rows.FirstOrDefault(r => r.Path.Equals(selectedPath, StringComparison.OrdinalIgnoreCase));
    }

    private int InsertChildren(TreeRow parent, int insertAt)
    {
        var count = 0;
        foreach (var child in ChildrenOf(parent))
        {
            child.IsExpanded = child.Node is not null && _expanded.Contains(child.Node.FullPath) && child.IsExpandable;
            Rows.Insert(insertAt + count, child);
            count++;

            if (child.IsExpanded)
                count += InsertChildren(child, insertAt + count);
        }

        return count;
    }

    /// <summary>Despliega o contrae una carpeta del árbol.</summary>
    public void Toggle(TreeRow row)
    {
        if (row.Node is null || !row.IsExpandable)
            return;

        var index = Rows.IndexOf(row);
        if (index < 0)
            return;

        if (row.IsExpanded)
        {
            row.IsExpanded = false;
            _expanded.Remove(row.Node.FullPath);
            while (index + 1 < Rows.Count && Rows[index + 1].Depth > row.Depth)
                Rows.RemoveAt(index + 1);
        }
        else
        {
            row.IsExpanded = true;
            _expanded.Add(row.Node.FullPath);
            InsertChildren(row, index + 1);
        }
    }

    private void OpenSelectedLocation()
    {
        if (SelectedRow is null)
            return;

        var path = SelectedRow.Path;
        var argument = SelectedRow.IsDirectory ? $"\"{path}\"" : $"/select,\"{path}\"";
        Process.Start(new ProcessStartInfo("explorer.exe", argument) { UseShellExecute = true });
    }

    private async Task RecycleSelectedRowAsync()
    {
        if (SelectedRow is not { CanRecycle: true } row)
            return;

        var answer = Dialogs.Show(T("Disk.Recycle.Confirm", row.Name, row.SizeText), T("Common.ConfirmTitle"),
            MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes)
            return;

        _recycling = true;
        OnPropertyChanged(nameof(IsBusy));
        StatusText = T("Disk.Recycling");
        try
        {
            var ok = await Task.Run(() => LargeFileScanner.SendToRecycleBin(row.Path));
            if (!ok)
            {
                StatusText = T("Disk.Recycle.Failed", row.Name);
                return;
            }

            if (row.Node is { } node)
                node.Detach();
            else
                row.File?.MarkDeleted();

            ChangeLog.Info(T("Log.FileRecycled", row.Name, row.SizeText));
            StatusText = T("Disk.Recycle.Done", row.Name, row.SizeText);
            RefreshAfterChange();
        }
        finally
        {
            _recycling = false;
            OnPropertyChanged(nameof(IsBusy));
            RecycleRowCommand.NotifyCanExecuteChanged();
        }
    }

    // ===================================================================== mapa

    private DirNode? _treemapNode;

    public IReadOnlyList<TreemapTile> TreemapTiles { get; private set; } = Array.Empty<TreemapTile>();
    public string TreemapPathText { get; private set; } = string.Empty;
    public RelayCommand TreemapBackCommand { get; }
    public RelayCommand TreemapRootCommand { get; }
    public RelayCommand<object?> TreemapClickCommand { get; }

    /// <param name="drill">Si una carpeta contiene casi todo (p. ej. AppData → Local), el mapa entra solo hasta el nivel donde ya hay información.</param>
    private void ShowInMap(DirNode node, bool switchTab = true, bool drill = true)
    {
        _treemapNode = drill ? DrillDominant(node) : node;
        RebuildTreemap();
        if (switchTab)
            SelectTab("Map");
    }

    private static DirNode DrillDominant(DirNode node)
    {
        // Máximo 4 saltos: se baja mientras una sola subcarpeta tenga el 85 % o más de lo que contiene.
        for (var hops = 0; hops < 4 && node.Children.Count > 0 && node.Size > 0; hops++)
        {
            var biggest = node.Children[0];
            if (biggest.Size < node.Size * 0.85)
                break;

            node = biggest;
        }

        return node;
    }

    private void RebuildTreemap()
    {
        if (_scan is null || _treemapNode is null)
        {
            TreemapTiles = Array.Empty<TreemapTile>();
            return;
        }

        // Si la carpeta mostrada se eliminó, se sube hasta una que siga existiendo.
        var node = _treemapNode;
        while (node.Parent is not null && !node.Parent.Children.Contains(node))
            node = node.Parent;
        _treemapNode = node;

        var tiles = new List<TreemapTile>();
        var index = 0;
        foreach (var directory in node.Children.Where(c => c.Size > 0))
        {
            var color = DiskColors.Folders[index++ % DiskColors.Folders.Length];
            tiles.Add(new TreemapTile(directory.Name, DiskFormat.Size(directory.Size), directory.Size, color, directory,
                T("Disk.Map.FolderTip", directory.FullPath, DiskFormat.Size(directory.Size), directory.FileCount),
                InnerTiles(directory)));
        }

        foreach (var file in node.BigFiles)
        {
            tiles.Add(new TreemapTile(file.Name, DiskFormat.Size(file.Size), file.Size, DiskColors.Of(file.Category), file,
                T("Disk.Map.FileTip", file.Path, DiskFormat.Size(file.Size), DiskFormat.Date(file.LastWrite))));
        }

        if (node.SmallSize > 0)
        {
            tiles.Add(new TreemapTile(T("Disk.SmallFiles", node.SmallCount), DiskFormat.Size(node.SmallSize), node.SmallSize, Color.FromRgb(0x3F, 0x3F, 0x4A), null,
                T("Disk.Map.SmallTip", node.SmallCount, DiskFormat.Size(node.SmallSize))));
        }

        tiles = tiles.OrderByDescending(t => t.Size).ToList();
        if (tiles.Count > MaxTreemapTiles)
        {
            var rest = tiles.Skip(MaxTreemapTiles).ToList();
            tiles = tiles.Take(MaxTreemapTiles).ToList();
            var restSize = rest.Sum(t => t.Size);
            tiles.Add(new TreemapTile(T("Disk.Map.Others", rest.Count), DiskFormat.Size(restSize), restSize, Color.FromRgb(0x2A, 0x2B, 0x38), null,
                T("Disk.Map.OthersTip", rest.Count, DiskFormat.Size(restSize))));
        }

        TreemapTiles = tiles;
        TreemapPathText = $"{node.FullPath}   ·   {DiskFormat.Size(node.Size)}";
        OnPropertyChanged(nameof(TreemapTiles));
        OnPropertyChanged(nameof(TreemapPathText));
        TreemapBackCommand.NotifyCanExecuteChanged();
        TreemapRootCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Contenido de una carpeta para dibujarlo dentro de su casilla en el mapa: subcarpetas, archivos grandes y el resto agrupado.</summary>
    private List<TreemapTile> InnerTiles(DirNode directory)
    {
        var inner = new List<TreemapTile>();
        var index = 3; // otro punto de partida en la paleta para que no coincida con la carpeta que lo contiene

        foreach (var child in directory.Children.Where(c => c.Size > 0))
        {
            var color = DiskColors.Folders[index++ % DiskColors.Folders.Length];
            inner.Add(new TreemapTile(child.Name, DiskFormat.Size(child.Size), child.Size, color, child,
                T("Disk.Map.FolderTip", child.FullPath, DiskFormat.Size(child.Size), child.FileCount)));
        }

        foreach (var file in directory.BigFiles)
        {
            inner.Add(new TreemapTile(file.Name, DiskFormat.Size(file.Size), file.Size, DiskColors.Of(file.Category), file,
                T("Disk.Map.FileTip", file.Path, DiskFormat.Size(file.Size), DiskFormat.Date(file.LastWrite))));
        }

        if (directory.SmallSize > 0)
        {
            inner.Add(new TreemapTile(T("Disk.SmallFiles", directory.SmallCount), DiskFormat.Size(directory.SmallSize), directory.SmallSize,
                Color.FromRgb(0x3F, 0x3F, 0x4A), null, T("Disk.Map.SmallTip", directory.SmallCount, DiskFormat.Size(directory.SmallSize))));
        }

        // Máximo de casillas por carpeta: más no se distinguirían.
        return inner.OrderByDescending(t => t.Size).Take(60).ToList();
    }

    private void OnTreemapClick(object? tag)
    {
        if (tag is DirNode directory)
        {
            _treemapNode = DrillDominant(directory);
            RebuildTreemap();
        }
        else if (tag is FileEntry file)
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{file.Path}\"") { UseShellExecute = true });
        }
    }

    // ================================================================== tipos

    public ObservableCollection<CategoryRow> Categories { get; } = new();
    public ObservableCollection<ExtensionRow> CategoryExtensions { get; } = new();

    private CategoryRow? _selectedCategory;

    public CategoryRow? SelectedCategory
    {
        get => _selectedCategory;
        set
        {
            if (SetProperty(ref _selectedCategory, value))
                LoadExtensions();
        }
    }

    private void BuildTypes()
    {
        Categories.Clear();
        CategoryExtensions.Clear();
        if (_scan is null)
            return;

        var grouped = _scan.Extensions
            .GroupBy(e => FileCategories.Of(e.Key))
            .Select(g => (Category: g.Key, Bytes: g.Sum(x => x.Value.Bytes), Count: g.Sum(x => x.Value.Count)))
            .Where(g => g.Bytes > 0)
            .OrderByDescending(g => g.Bytes)
            .ToList();

        var total = grouped.Sum(g => g.Bytes);
        foreach (var item in grouped)
            Categories.Add(new CategoryRow(item.Category, item.Bytes, item.Count, total, ShowCategoryFiles));

        SelectedCategory = Categories.FirstOrDefault();
    }

    private void LoadExtensions()
    {
        CategoryExtensions.Clear();
        if (_scan is null || SelectedCategory is null)
            return;

        foreach (var entry in _scan.Extensions.Where(e => FileCategories.Of(e.Key) == SelectedCategory.Category).OrderByDescending(e => e.Value.Bytes).Take(25))
        {
            var name = entry.Key.Length == 0 ? T("Disk.NoExtension") : entry.Key;
            CategoryExtensions.Add(new ExtensionRow(name, DiskFormat.Size(entry.Value.Bytes), entry.Value.Count.ToString("N0", CultureInfo.CurrentUICulture)));
        }
    }

    private void ShowCategoryFiles(CategoryRow row) => ApplyFilterAndShowFiles(1, 0, row.Category);

    // ================================================================ archivos

    private FilterOption<long> _sizeFilter;
    private FilterOption<int> _ageFilter;
    private FilterOption<FileCategory?> _categoryFilter;
    private string _filesSummary = string.Empty;
    private long _selectedFilesBytes;

    public IReadOnlyList<FilterOption<long>> SizeFilters { get; }
    public IReadOnlyList<FilterOption<int>> AgeFilters { get; }
    public IReadOnlyList<FilterOption<FileCategory?>> CategoryFilters { get; }
    public ObservableCollection<FileRow> Files { get; } = new();

    public RelayCommand SelectAllFilesCommand { get; }
    public RelayCommand SelectNoFilesCommand { get; }
    public AsyncRelayCommand RecycleFilesCommand { get; }

    public FilterOption<long> SizeFilter { get => _sizeFilter; set { if (value is not null && SetProperty(ref _sizeFilter, value)) RefreshFiles(); } }
    public FilterOption<int> AgeFilter { get => _ageFilter; set { if (value is not null && SetProperty(ref _ageFilter, value)) RefreshFiles(); } }
    public FilterOption<FileCategory?> CategoryFilter { get => _categoryFilter; set { if (value is not null && SetProperty(ref _categoryFilter, value)) RefreshFiles(); } }

    public string FilesSummary { get => _filesSummary; private set => SetProperty(ref _filesSummary, value); }
    public long SelectedFilesBytes => _selectedFilesBytes;
    public string SelectedFilesText => T("Disk.SelectedFiles", Files.Count(f => f.IsSelected), DiskFormat.Size(_selectedFilesBytes));

    private void ApplyFilterAndShowFiles(long minMb, int ageDays, FileCategory? category)
    {
        _sizeFilter = SizeFilters.OrderBy(o => Math.Abs(o.Value - minMb * 1024 * 1024)).First();
        _ageFilter = AgeFilters.OrderBy(o => Math.Abs(o.Value - ageDays)).First();
        _categoryFilter = CategoryFilters.First(o => o.Value == category);
        OnPropertyChanged(nameof(SizeFilter));
        OnPropertyChanged(nameof(AgeFilter));
        OnPropertyChanged(nameof(CategoryFilter));
        RefreshFiles();
        SelectTab("Files");
    }

    private void RefreshFiles()
    {
        Files.Clear();
        _selectedFilesBytes = 0;
        if (_scan is null)
        {
            FilesSummary = string.Empty;
            return;
        }

        var cutoff = _ageFilter.Value > 0 ? DateTime.Now.AddDays(-_ageFilter.Value) : DateTime.MaxValue;
        var matches = _scan.LiveBigFiles
            .Where(f => f.Size >= _sizeFilter.Value && f.LastWrite < cutoff && (_categoryFilter.Value is null || f.Category == _categoryFilter.Value))
            .ToList();

        foreach (var file in matches.OrderByDescending(f => f.Size).Take(MaxFilesShown))
            Files.Add(new FileRow(file, UpdateFileSelection));

        FilesSummary = T("Disk.FilesSummary", matches.Count, DiskFormat.Size(matches.Sum(f => f.Size)), Math.Min(matches.Count, MaxFilesShown));
        UpdateFileSelection();
    }

    private void SetFileSelection(bool selected)
    {
        foreach (var row in Files)
            row.IsSelected = selected;
    }

    private void UpdateFileSelection()
    {
        _selectedFilesBytes = Files.Where(f => f.IsSelected).Sum(f => f.File.Size);
        OnPropertyChanged(nameof(SelectedFilesBytes));
        OnPropertyChanged(nameof(SelectedFilesText));
        RecycleFilesCommand.NotifyCanExecuteChanged();
    }

    private async Task RecycleSelectedFilesAsync()
    {
        var selected = Files.Where(f => f.IsSelected).ToList();
        if (!ConfirmRecycle(selected.Count, _selectedFilesBytes))
            return;

        var (done, failed, freed) = await RecycleAsync(selected.Select(r => r.File).ToList());
        StatusText = T("Disk.Recycle.Batch", done, DiskFormat.Size(freed), failed);
        RefreshAfterChange();
    }

    // ============================================================== duplicados

    private CancellationTokenSource? _dupCts;
    private bool _isFindingDuplicates;
    private double _dupProgress;
    private bool _duplicatesSearched;
    private FilterOption<long> _dupSizeFilter;
    private FilterOption<int> _keepRule;

    public IReadOnlyList<FilterOption<long>> DuplicateSizeFilters { get; }
    public IReadOnlyList<FilterOption<int>> KeepRules { get; }
    public ObservableCollection<DuplicateGroupRow> DuplicateGroups { get; } = new();

    public AsyncRelayCommand FindDuplicatesCommand { get; }
    public RelayCommand CancelDuplicatesCommand { get; }
    public RelayCommand MarkDuplicatesCommand { get; }
    public RelayCommand UnmarkDuplicatesCommand { get; }
    public AsyncRelayCommand RecycleDuplicatesCommand { get; }

    public FilterOption<long> DuplicateSizeFilter { get => _dupSizeFilter; set { if (value is not null) SetProperty(ref _dupSizeFilter, value); } }
    public FilterOption<int> KeepRule { get => _keepRule; set { if (value is not null) SetProperty(ref _keepRule, value); } }
    public double DuplicateProgress { get => _dupProgress; private set => SetProperty(ref _dupProgress, value); }

    public bool DuplicatesSearched
    {
        get => _duplicatesSearched;
        private set
        {
            if (SetProperty(ref _duplicatesSearched, value))
                OnPropertyChanged(nameof(DuplicatesEmpty));
        }
    }

    public bool IsFindingDuplicates
    {
        get => _isFindingDuplicates;
        private set
        {
            if (SetProperty(ref _isFindingDuplicates, value))
            {
                FindDuplicatesCommand.NotifyCanExecuteChanged();
                CancelDuplicatesCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public bool DuplicatesEmpty => DuplicatesSearched && DuplicateGroups.Count == 0 && !IsFindingDuplicates;
    public long SelectedDuplicateBytes => DuplicateGroups.SelectMany(g => g.Files).Where(f => f.IsSelected).Sum(f => f.File.Size);

    public string DuplicateSummary => DuplicateGroups.Count == 0
        ? string.Empty
        : T("Disk.Dup.Summary", DuplicateGroups.Count, DiskFormat.Size(DuplicateGroups.Sum(g => g.Group.Wasted)));

    public string SelectedDuplicatesText => T("Disk.SelectedFiles", DuplicateGroups.SelectMany(g => g.Files).Count(f => f.IsSelected), DiskFormat.Size(SelectedDuplicateBytes));

    private async Task FindDuplicatesAsync()
    {
        if (_scan is null)
            return;

        IsFindingDuplicates = true;
        DuplicateProgress = 0;
        DuplicateGroups.Clear();
        _dupCts = new CancellationTokenSource();

        try
        {
            var progress = new Progress<double>(p => DuplicateProgress = p * 100);
            // WaitAsync: al cancelar, la interfaz se libera al instante aunque haya una lectura de disco a medias (el trabajo se corta solo enseguida).
            var groups = await DuplicateFinder.FindAsync(_scan.LiveBigFiles.ToList(), _dupSizeFilter.Value, progress, _dupCts.Token)
                .WaitAsync(_dupCts.Token);

            foreach (var group in groups)
                DuplicateGroups.Add(new DuplicateGroupRow(group, UpdateDuplicateSelection));

            DuplicatesSearched = true;
            StatusText = groups.Count == 0 ? T("Disk.Dup.None") : T("Disk.Dup.Found", groups.Count, DiskFormat.Size(groups.Sum(g => g.Wasted)));
            ChangeLog.Info(T("Log.DuplicatesFound", groups.Count, DiskFormat.Size(groups.Sum(g => g.Wasted))));
        }
        catch (OperationCanceledException)
        {
            StatusText = T("Disk.Dup.Cancelled");
        }
        finally
        {
            _dupCts?.Dispose();
            _dupCts = null;
            IsFindingDuplicates = false;
            BuildSuggestions();
            OnPropertyChanged(nameof(DuplicateSummary));
            OnPropertyChanged(nameof(DuplicatesEmpty));
            MarkDuplicatesCommand.NotifyCanExecuteChanged();
            UnmarkDuplicatesCommand.NotifyCanExecuteChanged();
            UpdateDuplicateSelection();
        }
    }

    /// <summary>Marca todas las copias de cada grupo MENOS una (la que se conserva según la regla elegida).</summary>
    private void MarkDuplicates()
    {
        foreach (var group in DuplicateGroups)
        {
            var keeper = _keepRule.Value switch
            {
                1 => group.Files.OrderByDescending(f => f.File.LastWrite).First(),
                2 => group.Files.OrderBy(f => f.File.Path.Length).ThenBy(f => f.File.LastWrite).First(),
                _ => group.Files.OrderBy(f => f.File.LastWrite).First(),
            };

            foreach (var row in group.Files)
                row.IsSelected = !ReferenceEquals(row, keeper);
        }
    }

    private void SetDuplicateSelection(Func<FileRow, bool> selector)
    {
        foreach (var row in DuplicateGroups.SelectMany(g => g.Files))
            row.IsSelected = selector(row);
    }

    private void UpdateDuplicateSelection()
    {
        OnPropertyChanged(nameof(SelectedDuplicateBytes));
        OnPropertyChanged(nameof(SelectedDuplicatesText));
        RecycleDuplicatesCommand.NotifyCanExecuteChanged();
    }

    private async Task RecycleSelectedDuplicatesAsync()
    {
        // Seguridad: en ningún grupo se pueden borrar todas las copias. Esos grupos se saltan.
        var toRecycle = new List<FileEntry>();
        var skippedGroups = 0;
        foreach (var group in DuplicateGroups)
        {
            var selected = group.Files.Where(f => f.IsSelected).ToList();
            if (selected.Count == group.Files.Count)
            {
                skippedGroups++;
                continue;
            }

            toRecycle.AddRange(selected.Select(f => f.File));
        }

        if (skippedGroups > 0)
            Dialogs.Show(T("Disk.Dup.AllSelected", skippedGroups), T("Common.Warning"), MessageBoxButton.OK, MessageBoxImage.Information);

        if (toRecycle.Count == 0 || !ConfirmRecycle(toRecycle.Count, toRecycle.Sum(f => f.Size)))
            return;

        var (done, failed, freed) = await RecycleAsync(toRecycle);
        StatusText = T("Disk.Recycle.Batch", done, DiskFormat.Size(freed), failed);
        RefreshAfterChange();
    }

    // ======================================================== papelera en lote

    private bool ConfirmRecycle(int count, long bytes) =>
        count > 0 && Dialogs.Show(T("Disk.Recycle.ConfirmBatch", count, DiskFormat.Size(bytes)), T("Common.ConfirmTitle"),
            MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;

    private async Task<(int Done, int Failed, long Freed)> RecycleAsync(List<FileEntry> files)
    {
        _recycling = true;
        OnPropertyChanged(nameof(IsBusy));
        int done = 0, failed = 0;
        long freed = 0;

        try
        {
            foreach (var file in files)
            {
                StatusText = $"{T("Disk.Recycling")} {done + failed + 1}/{files.Count}";
                var ok = !PathSafety.IsProtected(file.Path) && await Task.Run(() => LargeFileScanner.SendToRecycleBin(file.Path));
                if (ok)
                {
                    file.MarkDeleted();
                    done++;
                    freed += file.Size;
                }
                else
                {
                    failed++;
                }
            }

            ChangeLog.Info(T("Log.FilesRecycled", done, DiskFormat.Size(freed)));
        }
        finally
        {
            _recycling = false;
            OnPropertyChanged(nameof(IsBusy));
        }

        return (done, failed, freed);
    }

    // =============================================================== exportar

    private void Export()
    {
        if (_scan is null)
            return;

        var dialog = new SaveFileDialog
        {
            Filter = "CSV (*.csv)|*.csv",
            FileName = $"VGC-Disk-{DateTime.Now:yyyyMMdd-HHmm}.csv",
            DefaultExt = ".csv",
        };

        if (dialog.ShowDialog() != true)
            return;

        try
        {
            var csv = new StringBuilder();
            static string Q(string text) => "\"" + text.Replace("\"", "\"\"") + "\"";

            csv.AppendLine($"{Q(T("Disk.Csv.Folder"))};{Q(T("Disk.Csv.Size"))};{Q(T("Disk.Csv.Allocated"))};{Q(T("Disk.Csv.Files"))};{Q(T("Disk.Csv.Modified"))}");
            foreach (var node in Flatten(_scan.Root, 3).OrderByDescending(n => n.Size))
                csv.AppendLine($"{Q(node.FullPath)};{node.Size};{node.Allocated};{node.FileCount};{node.LastWrite:yyyy-MM-dd}");

            csv.AppendLine();
            csv.AppendLine($"{Q(T("Disk.Csv.File"))};{Q(T("Disk.Csv.Size"))};{Q(T("Disk.Csv.Type"))};{Q(T("Disk.Csv.Modified"))}");
            foreach (var file in _scan.LiveBigFiles.OrderByDescending(f => f.Size).Take(1000))
                csv.AppendLine($"{Q(file.Path)};{file.Size};{Q(T($"Disk.Cat.{file.Category}"))};{file.LastWrite:yyyy-MM-dd}");

            File.WriteAllText(dialog.FileName, csv.ToString(), new UTF8Encoding(true)); // con BOM: Excel respeta los acentos
            StatusText = T("Disk.Exported", dialog.FileName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusText = ex.Message;
        }
    }

    private static IEnumerable<DirNode> Flatten(DirNode node, int maxDepth, int depth = 0)
    {
        yield return node;
        if (depth >= maxDepth)
            yield break;

        foreach (var child in node.Children)
        {
            foreach (var descendant in Flatten(child, maxDepth, depth + 1))
                yield return descendant;
        }
    }
}
