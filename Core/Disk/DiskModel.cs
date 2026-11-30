using System.IO;

namespace WinForge.Core.Disk;

/// <summary>Un archivo "grande" (por encima del umbral del análisis). Los archivos pequeños solo cuentan en los totales de su carpeta.</summary>
public sealed class FileEntry
{
    public required string Path { get; init; }
    public required string Name { get; init; }
    public required string Extension { get; init; }
    public required long Size { get; init; }
    public required long Allocated { get; init; }
    public required DateTime LastWrite { get; init; }
    public required DirNode Parent { get; init; }

    /// <summary>true cuando se ha enviado a la papelera desde la app: las listas lo ocultan.</summary>
    public bool Deleted { get; private set; }

    public FileCategory Category => FileCategories.Of(Extension);

    /// <summary>Marca el archivo como eliminado y resta su tamaño de su carpeta y de todas las carpetas superiores.</summary>
    public void MarkDeleted()
    {
        if (Deleted)
            return;

        Deleted = true;
        Parent.BigFiles.Remove(this);
        Parent.OwnSize -= Size;
        Parent.OwnAllocated -= Allocated;
        Parent.OwnCount--;

        for (var node = Parent; node is not null; node = node.Parent)
        {
            node.Size -= Size;
            node.Allocated -= Allocated;
            node.FileCount--;
        }
    }
}

/// <summary>Una carpeta del análisis con los totales de todo lo que contiene (subcarpetas incluidas).</summary>
public sealed class DirNode
{
    public required string Name { get; init; }
    public required string FullPath { get; init; }
    public DirNode? Parent { get; init; }

    /// <summary>Tamaño lógico de todo el contenido (lo que mide el Explorador en "Tamaño").</summary>
    public long Size { get; internal set; }

    /// <summary>Espacio realmente ocupado en disco (se redondea al tamaño de clúster: muchos archivos pequeños pesan más de lo que parece).</summary>
    public long Allocated { get; internal set; }

    public int FileCount { get; internal set; }
    public int DirCount { get; internal set; }

    /// <summary>Solo los archivos que están directamente en esta carpeta.</summary>
    public long OwnSize { get; internal set; }
    public long OwnAllocated { get; internal set; }
    public int OwnCount { get; internal set; }

    /// <summary>De los archivos propios, los que no se guardan individualmente por ser pequeños (se agrupan en una fila).</summary>
    public long SmallSize { get; internal set; }
    public int SmallCount { get; internal set; }

    public DateTime LastWrite { get; internal set; }
    public bool AccessDenied { get; internal set; }

    public List<DirNode> Children { get; } = new();
    public List<FileEntry> BigFiles { get; } = new();

    public bool IsRoot => Parent is null;

    /// <summary>Quita esta carpeta del árbol y descuenta su contenido de las carpetas superiores (tras enviarla a la papelera).</summary>
    public void Detach()
    {
        if (Parent is null)
            return;

        for (var node = Parent; node is not null; node = node.Parent)
        {
            node.Size -= Size;
            node.Allocated -= Allocated;
            node.FileCount -= FileCount;
            node.DirCount -= DirCount + 1;
        }

        Parent.Children.Remove(this);
    }

    /// <summary>Ruta de carpetas desde la raíz hasta esta (para las "migas de pan" del mapa).</summary>
    public IEnumerable<DirNode> PathFromRoot()
    {
        var stack = new Stack<DirNode>();
        for (var node = this; node is not null; node = node.Parent)
            stack.Push(node);

        return stack;
    }
}

public sealed class ExtensionStat
{
    public long Bytes;
    public long Count;
}

/// <summary>Resultado completo de un análisis de disco.</summary>
public sealed class DiskScan
{
    public required DirNode Root { get; init; }
    public required IReadOnlyList<FileEntry> BigFiles { get; init; }
    public required IReadOnlyDictionary<string, ExtensionStat> Extensions { get; init; }
    public required TimeSpan Duration { get; init; }
    public required int ErrorCount { get; init; }
    public required long BigFileThreshold { get; init; }
    public required long ClusterSize { get; init; }

    public long TotalSize => Root.Size;
    public long TotalAllocated => Root.Allocated;
    public int TotalFiles => Root.FileCount;
    public int TotalFolders => Root.DirCount;

    public IEnumerable<FileEntry> LiveBigFiles => BigFiles.Where(f => !f.Deleted);
}

public sealed record ScanProgress(long Files, long Bytes, string CurrentPath, TimeSpan Elapsed);

public sealed class DuplicateGroup
{
    public required long Size { get; init; }
    public required List<FileEntry> Files { get; init; }

    /// <summary>Lo que se liberaría conservando solo una copia.</summary>
    public long Wasted => Size * (Files.Count - 1);
}

public enum FileCategory
{
    Video,
    Image,
    Audio,
    Document,
    Archive,
    DiskImage,
    Program,
    GameData,
    Database,
    Code,
    Temporary,
    Other,
}

public static class FileCategories
{
    private static readonly Dictionary<string, FileCategory> Map = Build();

    public static FileCategory Of(string extension) =>
        Map.TryGetValue(extension, out var category) ? category : FileCategory.Other;

    private static Dictionary<string, FileCategory> Build()
    {
        var map = new Dictionary<string, FileCategory>(StringComparer.OrdinalIgnoreCase);

        void Add(FileCategory category, string list)
        {
            foreach (var ext in list.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                map["." + ext] = category;
        }

        Add(FileCategory.Video, "mp4 mkv avi mov wmv webm flv m4v mpg mpeg ts m2ts vob 3gp");
        Add(FileCategory.Image, "jpg jpeg png gif bmp webp tif tiff heic heif raw cr2 cr3 nef arw dng psd ai svg ico xcf");
        Add(FileCategory.Audio, "mp3 wav flac aac ogg m4a wma opus aiff mid");
        Add(FileCategory.Document, "pdf doc docx xls xlsx ppt pptx txt rtf odt ods odp csv epub mobi md");
        Add(FileCategory.Archive, "zip rar 7z tar gz bz2 xz zst cab tgz");
        Add(FileCategory.DiskImage, "iso img vhd vhdx vmdk vdi wim esd nrg dmg");
        Add(FileCategory.Program, "exe dll msi sys msix appx appxbundle ocx scr");
        Add(FileCategory.GameData, "pak vpk bsp wad uasset umap upk bundle assets forge bank unity3d pck arc bik usm");
        Add(FileCategory.Database, "db sqlite sqlite3 mdb accdb mdf ldf bak sql");
        Add(FileCategory.Code, "cs js ts py java cpp c h hpp json xml html css go rs php lua rb kt swift");
        Add(FileCategory.Temporary, "tmp temp log dmp etl cache old chk crdownload part");
        return map;
    }
}
