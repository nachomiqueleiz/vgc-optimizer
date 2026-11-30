using System.IO;
using System.Security.Cryptography;

namespace WinForge.Core.Disk;

/// <summary>
/// Busca archivos idénticos en tres pasos para leer lo mínimo del disco: 1) mismo tamaño, 2) misma huella de los primeros
/// 64 KB, 3) misma huella SHA-256 del archivo entero. Solo los que pasan los tres pasos se consideran duplicados.
/// No toca lo que no se podría borrar de todos modos (carpetas protegidas del sistema) ni lo que leerlo tendría efectos
/// secundarios: archivos de OneDrive solo en la nube (leerlos los descargaría) y enlaces simbólicos.
/// </summary>
public static class DuplicateFinder
{
    private const int PartialBytes = 64 * 1024;

    // Atributos que Windows pone a los archivos "solo en la nube" (leerlos los descarga) y a los enlaces.
    private const FileAttributes RecallOnOpen = (FileAttributes)0x00040000;
    private const FileAttributes RecallOnDataAccess = (FileAttributes)0x00400000;
    private const FileAttributes Skipped = FileAttributes.Offline | FileAttributes.ReparsePoint | RecallOnOpen | RecallOnDataAccess;

    /// <summary>La parte de la barra de progreso que ocupa el paso de las huellas parciales (el resto es la huella completa).</summary>
    private const double PartialShare = 0.25;

    public static Task<List<DuplicateGroup>> FindAsync(IEnumerable<FileEntry> candidates, long minimumSize, IProgress<double>? progress, CancellationToken ct) =>
        Task.Run(() => Find(candidates, minimumSize, progress, ct), ct);

    private static bool IsPlainFile(string path)
    {
        try
        {
            return (File.GetAttributes(path) & Skipped) == 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static List<DuplicateGroup> Find(IEnumerable<FileEntry> candidates, long minimumSize, IProgress<double>? progress, CancellationToken ct)
    {
        var bySize = candidates
            .Where(f => !f.Deleted && f.Size >= minimumSize && !PathSafety.IsProtected(f.Path))
            .GroupBy(f => f.Size)
            .Where(g => g.Count() > 1)
            .ToList();

        var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 2, 4), CancellationToken = ct };
        var gate = new object();
        var groups = new List<DuplicateGroup>();
        var pending = new List<(long Size, List<FileEntry> Files)>();

        // El progreso solo se comunica cuando avanza de verdad (así no se inunda la interfaz con miles de avisos).
        double lastReported = -1;
        void Report(double value)
        {
            lock (gate)
            {
                if (value - lastReported < 0.002 && value < 1)
                    return;

                lastReported = value;
            }

            progress?.Report(Math.Min(1, value));
        }

        // ---- Paso 1 y 2: huella de los primeros 64 KB dentro de cada grupo del mismo tamaño.
        var filesTotal = bySize.Sum(g => g.Count());
        var filesDone = 0;

        Parallel.ForEach(bySize, options, sizeGroup =>
        {
            var plain = sizeGroup.Where(f => IsPlainFile(f.Path)).ToList();
            var partial = plain
                .Select(f => (File: f, Hash: SafeHash(f.Path, PartialBytes, ct, null)))
                .Where(x => x.Hash is not null)
                .GroupBy(x => x.Hash!)
                .Where(g => g.Count() > 1)
                .ToList();

            foreach (var sameStart in partial)
            {
                var files = sameStart.Select(x => x.File).ToList();
                lock (gate)
                {
                    // Si el archivo cabe en la huella parcial, ya es idéntico; si no, queda pendiente de la huella completa.
                    if (sizeGroup.Key <= PartialBytes)
                        groups.Add(new DuplicateGroup { Size = sizeGroup.Key, Files = files.OrderBy(f => f.LastWrite).ToList() });
                    else
                        pending.Add((sizeGroup.Key, files));
                }
            }

            var done = Interlocked.Add(ref filesDone, sizeGroup.Count());
            Report(PartialShare * done / Math.Max(1, filesTotal));
        });

        // ---- Paso 3: huella completa, solo de los que empiezan igual. El progreso se mide en bytes leídos.
        double bytesTotal = pending.Sum(p => (double)p.Size * p.Files.Count);
        long bytesDone = 0;

        Parallel.ForEach(pending, options, set =>
        {
            var hashed = set.Files
                .Select(f => (File: f, Hash: SafeHash(f.Path, long.MaxValue, ct, read =>
                {
                    var total = Interlocked.Add(ref bytesDone, read);
                    Report(PartialShare + (1 - PartialShare) * total / Math.Max(1, bytesTotal));
                })))
                .Where(x => x.Hash is not null);

            foreach (var identical in hashed.GroupBy(x => x.Hash!).Where(g => g.Count() > 1))
            {
                lock (gate)
                    groups.Add(new DuplicateGroup { Size = set.Size, Files = identical.Select(x => x.File).OrderBy(f => f.LastWrite).ToList() });
            }
        });

        progress?.Report(1);
        return groups.OrderByDescending(g => g.Wasted).ToList();
    }

    /// <summary>SHA-256 de los primeros <paramref name="limit"/> bytes. null si el archivo no se puede leer (en uso o sin permiso).</summary>
    private static string? SafeHash(string path, long limit, CancellationToken ct, Action<long>? onBytes)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);
            using var sha = SHA256.Create();

            var buffer = new byte[1 << 20];
            long remaining = limit;
            int read;
            while (remaining > 0 && (read = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining))) > 0)
            {
                ct.ThrowIfCancellationRequested();
                sha.TransformBlock(buffer, 0, read, null, 0);
                remaining -= read;
                onBytes?.Invoke(read);
            }

            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            return Convert.ToHexString(sha.Hash!);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
