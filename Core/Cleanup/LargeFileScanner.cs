using System.IO;
using System.Runtime.InteropServices;

namespace WinForge.Core.Cleanup;

public sealed record LargeFile(string Path, long Bytes, DateTime LastWrite)
{
    public string Directory => System.IO.Path.GetDirectoryName(Path) ?? string.Empty;
    public string Name => System.IO.Path.GetFileName(Path);

    /// <summary>Los archivos de Windows y de Program Files no se pueden borrar desde aquí (solo mostrar su ubicación).</summary>
    public bool CanDelete => !IsProtected(Path);

    private static bool IsProtected(string path)
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

        return StartsWith(path, windows) || StartsWith(path, programFiles) || StartsWith(path, programFilesX86);
    }

    private static bool StartsWith(string path, string folder) =>
        folder.Length > 0 && path.StartsWith(folder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Busca los archivos más grandes de una unidad o carpeta (recorre todo el árbol; puede tardar en discos grandes).</summary>
public static class LargeFileScanner
{
    private static readonly EnumerationOptions Options = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
    };

    public static Task<List<LargeFile>> ScanAsync(string root, int top, IProgress<long>? filesSeen, CancellationToken ct) =>
        Task.Run(() => Scan(root, top, filesSeen, ct), ct);

    private static List<LargeFile> Scan(string root, int top, IProgress<long>? filesSeen, CancellationToken ct)
    {
        // Montículo mínimo: la raíz es siempre el más pequeño de los "top" actuales, así se descarta rápido lo pequeño.
        var heap = new PriorityQueue<LargeFile, long>();
        long count = 0;

        foreach (var file in new DirectoryInfo(root).EnumerateFiles("*", Options))
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                var length = file.Length;
                if (heap.Count < top || length > heap.Peek().Bytes)
                {
                    heap.Enqueue(new LargeFile(file.FullName, length, file.LastWriteTime), length);
                    if (heap.Count > top)
                        heap.Dequeue();
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Archivo que desapareció o sin permiso: se ignora.
            }

            if (++count % 2000 == 0)
                filesSeen?.Report(count);
        }

        filesSeen?.Report(count);

        var result = new List<LargeFile>(heap.Count);
        while (heap.Count > 0)
            result.Add(heap.Dequeue());

        result.Reverse(); // de mayor a menor
        return result;
    }

    // ---------------------------------------------------- enviar a la papelera

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileOpStruct
    {
        public IntPtr Hwnd;
        public uint Func;
        public string From;
        public string? To;
        public ushort Flags;
        [MarshalAs(UnmanagedType.Bool)] public bool AnyOperationsAborted;
        public IntPtr NameMappings;
        public string? ProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation(ref ShFileOpStruct operation);

    private const uint FoDelete = 3;
    private const ushort FofSilent = 0x4;
    private const ushort FofNoConfirmation = 0x10;
    private const ushort FofAllowUndo = 0x40;
    private const ushort FofNoErrorUi = 0x400;

    /// <summary>Envía el archivo a la Papelera de reciclaje (se puede recuperar desde ahí). Devuelve false si falla.</summary>
    public static bool SendToRecycleBin(string path)
    {
        var operation = new ShFileOpStruct
        {
            Func = FoDelete,
            From = path + "\0\0", // la API exige una lista de rutas terminada en doble nulo
            Flags = (ushort)(FofAllowUndo | FofNoConfirmation | FofSilent | FofNoErrorUi),
        };

        return SHFileOperation(ref operation) == 0 && !operation.AnyOperationsAborted;
    }
}
