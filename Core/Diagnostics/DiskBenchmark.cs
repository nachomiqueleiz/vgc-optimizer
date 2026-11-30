using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace WinForge.Core.Diagnostics;

public sealed record DiskResult(string Drive, double SeqWriteMBs, double SeqReadMBs, double RandomReadIops, double RandomReadLatencyMs);

/// <summary>
/// Velocidad real de un disco: escritura y lectura secuencial (archivo de prueba de 256 MB, sin pasar por la caché de Windows en la lectura)
/// y lecturas aleatorias de 4 KB una a una. El archivo se crea en la raíz de la unidad y se borra al terminar.
/// </summary>
public static class DiskBenchmark
{
    private const int FileSize = 256 * 1024 * 1024;
    private const int Block = 1024 * 1024;
    private const int Sector = 4096;
    private const FileOptions NoBuffering = (FileOptions)0x20000000;

    public static async Task<DiskResult> RunAsync(string drive, IProgress<string> step, CancellationToken ct) =>
        await Task.Run(() => Run(drive, step, ct), ct);

    private static DiskResult Run(string drive, IProgress<string> step, CancellationToken ct)
    {
        var root = Path.GetPathRoot(drive) ?? drive;
        var folder = Path.Combine(root, "VGC-disk-test");
        string path;
        try
        {
            Directory.CreateDirectory(folder);
            path = Path.Combine(folder, "bench.tmp");
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            // Sin permiso para escribir en la raíz (unidad del sistema sin Administrador): se usa la carpeta temporal de la misma unidad.
            path = Path.Combine(Path.GetTempPath(), "VGC-disk-bench.tmp");
        }

        try
        {
            // ----- escritura secuencial (con WriteThrough: se escribe de verdad en el disco)
            step.Report("write");
            var buffer = new byte[Block];
            new Random(7).NextBytes(buffer);
            var sw = Stopwatch.StartNew();
            using (var write = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                for (var written = 0; written < FileSize; written += Block)
                {
                    ct.ThrowIfCancellationRequested();
                    write.Write(buffer, 0, Block);
                }

                write.Flush(true);
            }

            var seqWrite = FileSize / 1048576.0 / sw.Elapsed.TotalSeconds;

            // ----- lectura secuencial y aleatoria sin caché: buffers alineados al sector
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, NoBuffering);
            var aligned = AlignedBuffer(Block);
            {
                step.Report("read");
                sw.Restart();
                long offset = 0;
                while (offset < FileSize)
                {
                    ct.ThrowIfCancellationRequested();
                    var read = RandomAccess.Read(handle, aligned.AsSpan(0, Block), offset);
                    if (read <= 0)
                        break;

                    offset += read;
                }

                var seqRead = offset / 1048576.0 / sw.Elapsed.TotalSeconds;

                step.Report("random");
                var random = new Random(11);
                var small = aligned.AsSpan(0, Sector);
                var count = 0;
                sw.Restart();
                while (sw.Elapsed.TotalSeconds < 3)
                {
                    ct.ThrowIfCancellationRequested();
                    var position = (long)random.Next(0, FileSize / Sector) * Sector;
                    RandomAccess.Read(handle, small, position);
                    count++;
                }

                var seconds = sw.Elapsed.TotalSeconds;
                return new DiskResult(root.TrimEnd('\\'), seqWrite, seqRead, count / seconds, seconds * 1000.0 / count);
            }
        }
        finally
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);

                if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
                    Directory.Delete(folder);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Se borrará la próxima vez que se pase la prueba.
            }
        }
    }

    // La lectura sin caché exige que el buffer empiece en una dirección múltiplo del sector: se reserva un arreglo fijo en memoria y se
    // toma la porción alineada.
    private sealed class Aligned
    {
        private readonly byte[] _array;
        private readonly int _offset;

        public Aligned(int length)
        {
            _array = GC.AllocateArray<byte>(length + Sector, pinned: true);
            var address = (long)Marshal.UnsafeAddrOfPinnedArrayElement(_array, 0);
            _offset = (int)((Sector - address % Sector) % Sector);
        }

        public Span<byte> AsSpan(int start, int length) => _array.AsSpan(_offset + start, length);
    }

    private static Aligned AlignedBuffer(int length) => new(length);
}