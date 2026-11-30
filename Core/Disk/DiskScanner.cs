using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Enumeration;
using System.Runtime.InteropServices;

namespace WinForge.Core.Disk;

/// <summary>
/// Analiza una unidad o carpeta y construye el árbol con los tamaños de todo (como TreeSize). Recorre las carpetas en
/// paralelo, no sigue enlaces simbólicos ni uniones (evita bucles y duplicar espacio) e incluye archivos ocultos y de sistema.
/// </summary>
public static class DiskScanner
{
    /// <summary>Los archivos de este tamaño o más se guardan uno a uno (árbol, listas y duplicados); el resto solo suma a los totales.</summary>
    public const long BigFileThreshold = 1024 * 1024;

    private const FileAttributes RecallOnOpen = (FileAttributes)0x40000;
    private const FileAttributes RecallOnDataAccess = (FileAttributes)0x400000;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetDiskFreeSpaceW(string rootPath, out uint sectorsPerCluster, out uint bytesPerSector, out uint freeClusters, out uint totalClusters);

    private sealed class Context
    {
        public readonly CancellationToken Token;
        public readonly long Cluster;
        public readonly Stopwatch Clock = Stopwatch.StartNew();
        public readonly ConcurrentBag<FileEntry> Big = new();
        public readonly Dictionary<string, ExtensionStat> Extensions = new(StringComparer.OrdinalIgnoreCase);
        public readonly object ExtensionLock = new();
        public long Files;
        public long Bytes;
        public int Errors;
        public string Current = string.Empty;

        public Context(long cluster, CancellationToken token)
        {
            Cluster = cluster;
            Token = token;
        }
    }

    private readonly record struct Entry(string Name, bool IsDirectory, long Length, DateTime LastWrite, FileAttributes Attributes);

    public static Task<DiskScan> ScanAsync(string root, IProgress<ScanProgress>? progress, CancellationToken ct) =>
        Task.Run(() => Scan(root, progress, ct), ct);

    private static DiskScan Scan(string root, IProgress<ScanProgress>? progress, CancellationToken ct)
    {
        var full = Path.GetFullPath(root);
        var cluster = ClusterSizeOf(full);
        var context = new Context(cluster, ct);

        var rootNode = new DirNode
        {
            Name = Path.GetPathRoot(full) == full ? full : Path.GetFileName(full.TrimEnd('\\')),
            FullPath = full,
        };

        // Informe de progreso cada 250 ms desde un hilo propio, sin frenar el recorrido.
        using var reporter = new System.Threading.Timer(_ =>
            progress?.Report(new ScanProgress(Interlocked.Read(ref context.Files), Interlocked.Read(ref context.Bytes), context.Current, context.Clock.Elapsed)),
            null, TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(250));

        ScanDirectory(rootNode, context, depth: 0);
        context.Clock.Stop();

        progress?.Report(new ScanProgress(context.Files, context.Bytes, string.Empty, context.Clock.Elapsed));

        return new DiskScan
        {
            Root = rootNode,
            BigFiles = context.Big.ToArray(),
            Extensions = context.Extensions,
            Duration = context.Clock.Elapsed,
            ErrorCount = context.Errors,
            BigFileThreshold = BigFileThreshold,
            ClusterSize = cluster,
        };
    }

    private static long ClusterSizeOf(string path)
    {
        try
        {
            var volume = Path.GetPathRoot(path);
            if (volume is not null && GetDiskFreeSpaceW(volume, out var sectors, out var bytes, out _, out _))
                return Math.Max(512L, (long)sectors * bytes);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException)
        {
            // Se usa el valor habitual de NTFS.
        }

        return 4096;
    }

    private static void ScanDirectory(DirNode node, Context ctx, int depth)
    {
        ctx.Token.ThrowIfCancellationRequested();
        ctx.Current = node.FullPath;

        var options = new EnumerationOptions
        {
            AttributesToSkip = 0, // incluye ocultos y de sistema
            IgnoreInaccessible = true,
            RecurseSubdirectories = false,
            ReturnSpecialDirectories = false,
        };

        var entries = new List<Entry>();
        try
        {
            var enumerable = new FileSystemEnumerable<Entry>(node.FullPath,
                (ref FileSystemEntry e) => new Entry(e.FileName.ToString(), e.IsDirectory, e.IsDirectory ? 0 : e.Length, e.LastWriteTimeUtc.LocalDateTime, e.Attributes),
                options);

            entries.AddRange(enumerable);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            node.AccessDenied = true;
            Interlocked.Increment(ref ctx.Errors);
            return;
        }

        var subdirectories = new List<DirNode>();
        var localExtensions = new Dictionary<string, (long Bytes, long Count)>(StringComparer.OrdinalIgnoreCase);
        long filesInDir = 0, bytesInDir = 0;
        var latest = DateTime.MinValue;

        foreach (var entry in entries)
        {
            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                continue; // enlaces simbólicos y uniones: no se siguen

            if (entry.IsDirectory)
            {
                subdirectories.Add(new DirNode { Name = entry.Name, FullPath = Path.Combine(node.FullPath, entry.Name), Parent = node });
                continue;
            }

            var length = entry.Length;
            // Archivos de OneDrive "solo en la nube": cuentan en tamaño lógico pero no ocupan espacio en este disco.
            var onDisk = entry.Attributes.HasFlag(FileAttributes.Offline) || entry.Attributes.HasFlag(RecallOnOpen) || entry.Attributes.HasFlag(RecallOnDataAccess)
                ? 0
                : length == 0 ? 0 : (length + ctx.Cluster - 1) / ctx.Cluster * ctx.Cluster;

            node.OwnSize += length;
            node.OwnAllocated += onDisk;
            node.OwnCount++;
            filesInDir++;
            bytesInDir += length;
            if (entry.LastWrite > latest)
                latest = entry.LastWrite;

            var extension = Path.GetExtension(entry.Name);
            localExtensions.TryGetValue(extension, out var current);
            localExtensions[extension] = (current.Bytes + length, current.Count + 1);

            if (length >= BigFileThreshold)
            {
                var file = new FileEntry
                {
                    Path = Path.Combine(node.FullPath, entry.Name),
                    Name = entry.Name,
                    Extension = extension,
                    Size = length,
                    Allocated = onDisk,
                    LastWrite = entry.LastWrite,
                    Parent = node,
                };

                node.BigFiles.Add(file);
                ctx.Big.Add(file);
            }
            else
            {
                node.SmallSize += length;
                node.SmallCount++;
            }
        }

        Interlocked.Add(ref ctx.Files, filesInDir);
        Interlocked.Add(ref ctx.Bytes, bytesInDir);

        lock (ctx.ExtensionLock)
        {
            foreach (var (extension, stat) in localExtensions)
            {
                if (!ctx.Extensions.TryGetValue(extension, out var total))
                    ctx.Extensions[extension] = total = new ExtensionStat();

                total.Bytes += stat.Bytes;
                total.Count += stat.Count;
            }
        }

        // En los dos primeros niveles las subcarpetas se recorren en paralelo; más abajo no compensa.
        if (depth <= 1 && subdirectories.Count > 1)
        {
            Parallel.ForEach(subdirectories,
                new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8), CancellationToken = ctx.Token },
                child => ScanDirectory(child, ctx, depth + 1));
        }
        else
        {
            foreach (var child in subdirectories)
                ScanDirectory(child, ctx, depth + 1);
        }

        // Totales: se calculan al volver de la recursión (las subcarpetas ya están completas).
        node.Size = node.OwnSize;
        node.Allocated = node.OwnAllocated;
        node.FileCount = node.OwnCount;
        node.DirCount = subdirectories.Count;
        node.LastWrite = latest;

        foreach (var child in subdirectories)
        {
            node.Children.Add(child);
            node.Size += child.Size;
            node.Allocated += child.Allocated;
            node.FileCount += child.FileCount;
            node.DirCount += child.DirCount;
            if (child.LastWrite > node.LastWrite)
                node.LastWrite = child.LastWrite;
        }

        node.Children.Sort((a, b) => b.Size.CompareTo(a.Size));
    }
}
