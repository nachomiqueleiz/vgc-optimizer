using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.Input;
using WinForge.Core.Disk;
using WinForge.Core.Memory;

namespace WinForge.ViewModels;

/// <summary>Colores por tipo de archivo, usados en el mapa, en los tipos y en la leyenda.</summary>
public static class DiskColors
{
    public static Color Of(FileCategory category) => category switch
    {
        FileCategory.Video => Color.FromRgb(0xF8, 0x71, 0x71),
        FileCategory.Image => Color.FromRgb(0x34, 0xD3, 0x99),
        FileCategory.Audio => Color.FromRgb(0xFB, 0xBF, 0x24),
        FileCategory.Document => Color.FromRgb(0x60, 0xA5, 0xFA),
        FileCategory.Archive => Color.FromRgb(0xA7, 0x8B, 0xFA),
        FileCategory.DiskImage => Color.FromRgb(0xF4, 0x72, 0xB6),
        FileCategory.Program => Color.FromRgb(0x94, 0xA3, 0xB8),
        FileCategory.GameData => Color.FromRgb(0xFB, 0x92, 0x3C),
        FileCategory.Database => Color.FromRgb(0x2D, 0xD4, 0xBF),
        FileCategory.Code => Color.FromRgb(0x38, 0xBD, 0xF8),
        FileCategory.Temporary => Color.FromRgb(0xA3, 0xE6, 0x35),
        _ => Color.FromRgb(0x6B, 0x72, 0x80),
    };

    /// <summary>Tonos de violeta para las carpetas del mapa (se alternan para distinguirlas).</summary>
    public static readonly Color[] Folders =
    {
        Color.FromRgb(0x6D, 0x28, 0xD9), Color.FromRgb(0x5B, 0x21, 0xB6), Color.FromRgb(0x7C, 0x3A, 0xED),
        Color.FromRgb(0x4C, 0x1D, 0x95), Color.FromRgb(0x82, 0x4B, 0xEE), Color.FromRgb(0x58, 0x2C, 0xA8),
    };

    public static Brush BrushOf(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}

internal static class DiskFormat
{
    public static string Size(long bytes) => ByteFormat.Format((ulong)Math.Max(0, bytes));

    public static string Date(DateTime date) => date == DateTime.MinValue ? "—" : date.ToString("d", CultureInfo.CurrentUICulture);

    public static string Age(DateTime date, Func<string, object[], string> t)
    {
        if (date == DateTime.MinValue)
            return "—";

        var days = (DateTime.Now - date).TotalDays;
        if (days < 31)
            return t("Disk.Age.Days", new object[] { Math.Max(0, (int)days) });
        if (days < 365)
            return t("Disk.Age.Months", new object[] { (int)(days / 30.4) });

        return t("Disk.Age.Years", new object[] { Math.Round(days / 365.25, 1) });
    }
}

/// <summary>Un destino de análisis: una unidad o una carpeta habitual.</summary>
public sealed class ScanTarget
{
    public required string Path { get; init; }
    public required string Label { get; init; }
}

/// <summary>Pestaña del analizador.</summary>
public sealed class DiskTab : LocalizedObject
{
    public DiskTab(string key, string glyph)
    {
        Key = key;
        Glyph = glyph;
    }

    public string Key { get; }
    public string Glyph { get; }
    public string Title => T($"Disk.Tab.{Key}");
}

/// <summary>Opción de un desplegable de filtro (tamaño mínimo, antigüedad, tipo…).</summary>
public sealed class FilterOption<TValue> : LocalizedObject
{
    private readonly Func<string> _label;

    public FilterOption(TValue value, Func<string> label)
    {
        Value = value;
        _label = label;
    }

    public TValue Value { get; }
    public string Label => _label();
}

/// <summary>Fila del árbol de carpetas: una carpeta, un archivo grande o el grupo de "archivos pequeños" de una carpeta.</summary>
public sealed class TreeRow : LocalizedObject
{
    private readonly DiskAnalyzerViewModel _owner;
    private readonly long _parentSize;
    private bool _isExpanded;

    public TreeRow(DiskAnalyzerViewModel owner, int depth, DirNode? node, FileEntry? file, DirNode? smallParent, long parentSize)
    {
        _owner = owner;
        _parentSize = Math.Max(1, parentSize);
        Depth = depth;
        Node = node;
        File = file;
        SmallParent = smallParent;
        ToggleCommand = new RelayCommand(() => _owner.Toggle(this), () => IsExpandable);
    }

    public int Depth { get; }
    public DirNode? Node { get; }
    public FileEntry? File { get; }
    public DirNode? SmallParent { get; }
    public RelayCommand ToggleCommand { get; }

    public bool IsDirectory => Node is not null;
    public bool IsSmallFiles => SmallParent is not null;
    public Thickness Indent => new(Depth * 18, 0, 0, 0);

    public string Name => Node is not null ? (Node.IsRoot ? Node.FullPath : Node.Name)
        : File is not null ? File.Name
        : T("Disk.SmallFiles", SmallParent!.SmallCount);

    public string Path => Node?.FullPath ?? File?.Path ?? SmallParent!.FullPath;
    public string Glyph => Node is not null ? "" : "";
    public long Size => Node?.Size ?? File?.Size ?? SmallParent!.SmallSize;

    public long AllocatedBytes => Node?.Allocated ?? File?.Allocated
        ?? Math.Max(0, SmallParent!.OwnAllocated - SmallParent.BigFiles.Sum(f => f.Allocated));

    public double Percent => Math.Clamp(Size * 100.0 / _parentSize, 0, 100);
    public string PercentText => Percent < 0.1 ? "<0,1%" : $"{Percent:0.#}%";
    public string SizeText => DiskFormat.Size(Size);
    public string AllocatedText => DiskFormat.Size(AllocatedBytes);
    public string FilesText => Node is not null ? Node.FileCount.ToString("N0", CultureInfo.CurrentUICulture) : File is null ? SmallParent!.SmallCount.ToString("N0", CultureInfo.CurrentUICulture) : "";
    public string DateText => DiskFormat.Date(Node?.LastWrite ?? File?.LastWrite ?? SmallParent!.LastWrite);
    public bool AccessDenied => Node?.AccessDenied == true;

    /// <summary>Se puede enviar a la papelera (no es la raíz, ni el grupo de pequeños, ni una ruta del sistema).</summary>
    public bool CanRecycle => !IsSmallFiles && Node?.IsRoot != true && !PathSafety.IsProtected(Path);

    public bool IsExpandable => Node is not null && (Node.Children.Count > 0 || Node.BigFiles.Count > 0 || Node.SmallCount > 0);

    public bool IsExpanded
    {
        get => _isExpanded;
        set => SetProperty(ref _isExpanded, value);
    }
}

/// <summary>Archivo de las listas "Archivos" y "Duplicados", con casilla para elegirlo.</summary>
public sealed class FileRow : LocalizedObject
{
    private readonly Action _selectionChanged;
    private bool _isSelected;

    public FileRow(FileEntry file, Action selectionChanged)
    {
        File = file;
        _selectionChanged = selectionChanged;
        OpenLocationCommand = new RelayCommand(() =>
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{file.Path}\"") { UseShellExecute = true }));
    }

    public FileEntry File { get; }
    public RelayCommand OpenLocationCommand { get; }
    public string Name => File.Name;
    public string Directory => File.Parent.FullPath;
    public string Path => File.Path;
    public string SizeText => DiskFormat.Size(File.Size);
    public string DateText => DiskFormat.Date(File.LastWrite);
    public string AgeText => DiskFormat.Age(File.LastWrite, (key, args) => T(key, args));
    public string CategoryText => T($"Disk.Cat.{File.Category}");
    public Brush CategoryBrush => DiskColors.BrushOf(DiskColors.Of(File.Category));
    public bool CanRecycle => !PathSafety.IsProtected(File.Path);

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (value && !CanRecycle)
                return;

            if (SetProperty(ref _isSelected, value))
                _selectionChanged();
        }
    }
}

public sealed class DuplicateGroupRow : LocalizedObject
{
    public DuplicateGroupRow(DuplicateGroup group, Action selectionChanged)
    {
        Group = group;
        Files = new ObservableCollection<FileRow>(group.Files.Select(f => new FileRow(f, selectionChanged)));
    }

    public DuplicateGroup Group { get; }
    public ObservableCollection<FileRow> Files { get; }
    public string Title => T("Disk.Dup.GroupTitle", Group.Files.Count, DiskFormat.Size(Group.Size), DiskFormat.Size(Group.Wasted));
}

/// <summary>Una fila de "Tipos de archivo": categoría, espacio, número de archivos y barra de porcentaje.</summary>
public sealed class CategoryRow : LocalizedObject
{
    public CategoryRow(FileCategory category, long bytes, long count, long totalBytes, Action<CategoryRow> show)
    {
        Category = category;
        Bytes = bytes;
        Count = count;
        Percent = totalBytes > 0 ? bytes * 100.0 / totalBytes : 0;
        Brush = DiskColors.BrushOf(DiskColors.Of(category));
        ShowFilesCommand = new RelayCommand(() => show(this));
    }

    public FileCategory Category { get; }
    public long Bytes { get; }
    public long Count { get; }
    public double Percent { get; }
    public Brush Brush { get; }
    public RelayCommand ShowFilesCommand { get; }
    public string Name => T($"Disk.Cat.{Category}");
    public string SizeText => DiskFormat.Size(Bytes);
    public string CountText => Count.ToString("N0", CultureInfo.CurrentUICulture);
    public string PercentText => $"{Percent:0.#}%";
}

public sealed record ExtensionRow(string Extension, string SizeText, string CountText);

/// <summary>Carpeta destacada del resumen (las más grandes del nivel superior).</summary>
public sealed class TopFolderRow : LocalizedObject
{
    public TopFolderRow(DirNode node, long total, Action<DirNode> open)
    {
        Node = node;
        Percent = total > 0 ? node.Size * 100.0 / total : 0;
        OpenCommand = new RelayCommand(() => open(node));
    }

    public DirNode Node { get; }
    public double Percent { get; }
    public RelayCommand OpenCommand { get; }
    public string Name => Node.Name;
    public string SizeText => DiskFormat.Size(Node.Size);
    public string PercentText => $"{Percent:0.#}%";
}

/// <summary>Recomendación de limpieza del resumen, con lo que se podría liberar y un botón para ir a hacerlo.</summary>
public sealed class SuggestionRow : LocalizedObject
{
    private readonly string _titleKey;
    private readonly string _detailKey;
    private readonly object[] _detailArgs;
    private readonly string _actionKey;

    public SuggestionRow(string titleKey, string detailKey, object[] detailArgs, long savings, string actionKey, Action action)
    {
        _titleKey = titleKey;
        _detailKey = detailKey;
        _detailArgs = detailArgs;
        _actionKey = actionKey;
        Savings = savings;
        ActionCommand = new RelayCommand(action);
    }

    public long Savings { get; }
    public RelayCommand ActionCommand { get; }
    public string Title => T(_titleKey);
    public string Detail => T(_detailKey, _detailArgs);
    public string ActionText => T(_actionKey);
    public bool HasSavings => Savings > 0;
    public string SavingsText => DiskFormat.Size(Savings);
}
