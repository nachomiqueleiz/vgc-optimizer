using System.IO;
using System.Runtime.InteropServices;

namespace WinForge.Core.Cleanup;

/// <summary>Una categoría de archivos que se pueden limpiar sin riesgo (se regeneran solos).</summary>
public sealed class CleanCategory
{
    public required string Id { get; init; }

    /// <summary>Carpetas (o archivos sueltos) de la categoría; admite comodines resueltos en el momento de escanear.</summary>
    public required Func<IEnumerable<string>> Paths { get; init; }

    /// <summary>Marcada por defecto: no hay ningún efecto secundario apreciable.</summary>
    public bool Recommended { get; init; }

    /// <summary>La papelera no es una carpeta normal: se consulta y vacía con la API de Windows.</summary>
    public bool IsRecycleBin { get; init; }

    /// <summary>
    /// Los archivos modificados hace menos de estos minutos no se tocan: en las carpetas Temp otros programas guardan ahí lo que
    /// están usando AHORA, y borrarlo les rompe el trabajo. 0 = se borra todo.
    /// </summary>
    public int MinAgeMinutes { get; init; }

    public string NameKey => $"Clean.{Id}.Name";
    public string DescriptionKey => $"Clean.{Id}.Desc";
}

/// <param name="FoldersFound">Cuántas de las carpetas de la categoría existen en este equipo.</param>
/// <param name="RecentSkipped">Archivos demasiado recientes que no se cuentan ni se borran.</param>
public sealed record ScanResult(long Bytes, int Files, int FoldersFound = 0, int RecentSkipped = 0);

public enum BlockReason
{
    None,
    InUse,
    AccessDenied,
    Other,
}

/// <summary>Lo que pasó de verdad al limpiar una categoría: qué se borró, qué no y por qué.</summary>
public sealed record CleanReport(long Freed, int Deleted, int InUse, int Denied, int Other, int RecentSkipped, int FoldersFound, string Folders)
{
    public int Failed => InUse + Denied + Other;

    /// <summary>El motivo más frecuente de los archivos que no se pudieron borrar.</summary>
    public BlockReason MainReason =>
        Failed == 0 ? BlockReason.None
        : InUse >= Denied && InUse >= Other ? BlockReason.InUse
        : Denied >= Other ? BlockReason.AccessDenied
        : BlockReason.Other;
}

public static class DiskCleaner
{
    private static readonly EnumerationOptions Recursive = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint, // no seguir enlaces: evita bucles y salir de la carpeta
    };

    // Las carpetas personales son las del usuario de la SESIÓN, no las de la cuenta con la que se elevó la app.
    private static string Local => UserFolders.Local;
    private static string Windows => Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    private static string ProgramData => Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);

    public static IReadOnlyList<CleanCategory> Categories { get; } = new List<CleanCategory>
    {
        new() { Id = "UserTemp", Recommended = true, MinAgeMinutes = 60, Paths = UserTempPaths },
        new() { Id = "WindowsTemp", Recommended = true, MinAgeMinutes = 60, Paths = () => new[] { Path.Combine(Windows, "Temp") } },
        new() { Id = "WindowsUpdate", Recommended = true, Paths = () => new[] { Path.Combine(Windows, @"SoftwareDistribution\Download") } },
        new()
        {
            Id = "DeliveryOptimization", Recommended = true,
            Paths = () => new[] { Path.Combine(Windows, @"ServiceProfiles\NetworkService\AppData\Local\Microsoft\Windows\DeliveryOptimization\Cache") },
        },
        new() { Id = "BrowserCache", Recommended = true, Paths = BrowserCachePaths },
        new()
        {
            Id = "CrashDumps", Recommended = true,
            Paths = () => new[]
            {
                Path.Combine(Local, "CrashDumps"), Path.Combine(Windows, "Minidump"), Path.Combine(Windows, "MEMORY.DMP"),
                Path.Combine(ProgramData, @"Microsoft\Windows\WER\ReportArchive"), Path.Combine(ProgramData, @"Microsoft\Windows\WER\ReportQueue"),
            },
        },
        new()
        {
            Id = "ShaderCache", Recommended = false,
            Paths = () => new[]
            {
                Path.Combine(Local, @"NVIDIA\DXCache"), Path.Combine(Local, @"NVIDIA\GLCache"), Path.Combine(ProgramData, @"NVIDIA Corporation\NV_Cache"),
                Path.Combine(Local, @"AMD\DxCache"), Path.Combine(Local, @"AMD\GLCache"), Path.Combine(Local, "D3DSCache"),
                Path.Combine(Local, @"Intel\ShaderCache"),
            },
        },
        new() { Id = "RecycleBin", Recommended = false, IsRecycleBin = true, Paths = () => Array.Empty<string>() },
    };

    /// <summary>La carpeta Temp del usuario de la sesión y, si la app corre con otra cuenta, también la de esa cuenta.</summary>
    private static IEnumerable<string> UserTempPaths()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in new[] { Path.Combine(UserFolders.Local, "Temp"), Path.GetTempPath() })
        {
            var normalized = Path.TrimEndingDirectorySeparator(path);
            if (seen.Add(normalized))
                yield return normalized;
        }
    }

    /// <summary>Cachés de Chrome, Edge, Brave y Firefox (solo caché: cookies, contraseñas e historial no se tocan).</summary>
    private static IEnumerable<string> BrowserCachePaths()
    {
        var chromium = new[]
        {
            Path.Combine(Local, @"Google\Chrome\User Data"),
            Path.Combine(Local, @"Microsoft\Edge\User Data"),
            Path.Combine(Local, @"BraveSoftware\Brave-Browser\User Data"),
        };

        foreach (var root in chromium.Where(Directory.Exists))
        {
            foreach (var profile in SafeDirectories(root, "*").Where(d =>
                         Path.GetFileName(d) == "Default" || Path.GetFileName(d).StartsWith("Profile ", StringComparison.Ordinal)))
            {
                yield return Path.Combine(profile, @"Cache\Cache_Data");
                yield return Path.Combine(profile, "Code Cache");
                yield return Path.Combine(profile, "GPUCache");
            }
        }

        var firefox = Path.Combine(Local, @"Mozilla\Firefox\Profiles");
        if (Directory.Exists(firefox))
        {
            foreach (var profile in SafeDirectories(firefox, "*"))
                yield return Path.Combine(profile, "cache2");
        }
    }

    private static IEnumerable<string> SafeDirectories(string root, string pattern)
    {
        try
        {
            return Directory.GetDirectories(root, pattern);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Array.Empty<string>();
        }
    }

    private static bool IsTooRecent(CleanCategory category, FileInfo file)
    {
        if (category.MinAgeMinutes <= 0)
            return false;

        try
        {
            var newest = file.LastWriteTimeUtc > file.CreationTimeUtc ? file.LastWriteTimeUtc : file.CreationTimeUtc;
            return newest > DateTime.UtcNow.AddMinutes(-category.MinAgeMinutes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // ------------------------------------------------------------------ escaneo

    public static Task<ScanResult> ScanAsync(CleanCategory category, CancellationToken ct) =>
        Task.Run(() => Scan(category, ct), ct);

    private static ScanResult Scan(CleanCategory category, CancellationToken ct)
    {
        if (category.IsRecycleBin)
            return QueryRecycleBin();

        long bytes = 0;
        var files = 0;
        var folders = 0;
        var recent = 0;
        foreach (var path in category.Paths())
        {
            if (!File.Exists(path) && !Directory.Exists(path))
                continue;

            folders++;
            foreach (var file in EnumerateFiles(path))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (IsTooRecent(category, file))
                    {
                        recent++;
                        continue;
                    }

                    bytes += file.Length;
                    files++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Archivo que desapareció o sin permiso: no cuenta.
                }
            }
        }

        return new ScanResult(bytes, files, folders, recent);
    }

    private static IEnumerable<FileInfo> EnumerateFiles(string path)
    {
        if (File.Exists(path))
            return new[] { new FileInfo(path) };

        if (!Directory.Exists(path))
            return Array.Empty<FileInfo>();

        return new DirectoryInfo(path).EnumerateFiles("*", Recursive);
    }

    // ------------------------------------------------------------------ limpieza

    /// <summary>Borra los archivos de la categoría y cuenta con detalle qué se pudo borrar y qué no (y por qué).</summary>
    public static Task<CleanReport> CleanAsync(CleanCategory category, CancellationToken ct) =>
        Task.Run(() => Clean(category, ct), ct);

    private static CleanReport Clean(CleanCategory category, CancellationToken ct)
    {
        if (category.IsRecycleBin)
        {
            var before = QueryRecycleBin();
            EmptyRecycleBin();
            var after = QueryRecycleBin();
            var freed = Math.Max(0, before.Bytes - after.Bytes);
            var left = Math.Max(0, after.Files);
            return new CleanReport(freed, Math.Max(0, before.Files - after.Files), left, 0, 0, 0, 1, "$Recycle.Bin");
        }

        long freedBytes = 0;
        int deleted = 0, inUse = 0, denied = 0, other = 0, recent = 0, folders = 0;
        var folderNames = new List<string>();

        foreach (var path in category.Paths())
        {
            if (!File.Exists(path) && !Directory.Exists(path))
                continue;

            folders++;
            folderNames.Add(path);

            foreach (var file in EnumerateFiles(path).ToList())
            {
                ct.ThrowIfCancellationRequested();
                if (IsTooRecent(category, file))
                {
                    recent++;
                    continue;
                }

                var (size, reason) = TryDelete(file);
                switch (reason)
                {
                    case BlockReason.None: freedBytes += size; deleted++; break;
                    case BlockReason.InUse: inUse++; break;
                    case BlockReason.AccessDenied: denied++; break;
                    default: other++; break;
                }
            }

            if (Directory.Exists(path))
                DeleteEmptyDirectories(path);
        }

        return new CleanReport(freedBytes, deleted, inUse, denied, other, recent, folders, string.Join("; ", folderNames.Take(3)));
    }

    private static (long Size, BlockReason Reason) TryDelete(FileInfo file)
    {
        try
        {
            var size = file.Length;
            file.Attributes = FileAttributes.Normal;
            file.Delete();
            return (size, BlockReason.None);
        }
        catch (FileNotFoundException)
        {
            return (0, BlockReason.None); // ya no estaba (otro programa lo borró antes): no es un fallo
        }
        catch (DirectoryNotFoundException)
        {
            return (0, BlockReason.None);
        }
        catch (UnauthorizedAccessException)
        {
            return (0, BlockReason.AccessDenied);
        }
        catch (IOException ex)
        {
            // ERROR_SHARING_VIOLATION (32) y ERROR_LOCK_VIOLATION (33): otro programa tiene el archivo abierto.
            var code = ex.HResult & 0xFFFF;
            return (0, code is 32 or 33 ? BlockReason.InUse : BlockReason.Other);
        }
    }

    private static void DeleteEmptyDirectories(string root)
    {
        try
        {
            foreach (var directory in new DirectoryInfo(root).EnumerateDirectories("*", Recursive).OrderByDescending(d => d.FullName.Length).ToList())
            {
                try
                {
                    if (!directory.EnumerateFileSystemInfos().Any())
                        directory.Delete();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Se queda: no es crítico.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Sin acceso a la carpeta.
        }
    }

    // ------------------------------------------------------------------ papelera

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct ShQueryRbInfo
    {
        public int Size;
        public long SizeInBytes;
        public long NumItems;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBin(string? rootPath, ref ShQueryRbInfo info);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBin(IntPtr hwnd, string? rootPath, uint flags);

    private const uint ShErbNoConfirmation = 0x1;
    private const uint ShErbNoProgressUi = 0x2;
    private const uint ShErbNoSound = 0x4;

    /// <summary>
    /// La papelera es POR USUARIO. Las funciones de Windows hablan de la del usuario con el que corre la app: si se elevó con otra
    /// cuenta de administrador verían la papelera de esa cuenta (vacía) y no la del usuario. En ese caso se mira directamente la
    /// carpeta de su SID en cada disco ($Recycle.Bin\SID).
    /// </summary>
    private static bool UseSessionUserRecycleBin => UserFolders.SessionUser is not null && UserFolders.SessionSid is not null;

    private static IEnumerable<string> SessionRecycleBins()
    {
        if (UserFolders.SessionSid is not { } sid)
            return Array.Empty<string>();

        return DriveInfo.GetDrives()
            .Where(d => d.DriveType == DriveType.Fixed && d.IsReady)
            .Select(d => Path.Combine(d.RootDirectory.FullName, "$Recycle.Bin", sid))
            .Where(Directory.Exists)
            .ToList();
    }

    private static ScanResult QueryRecycleBin()
    {
        if (UseSessionUserRecycleBin)
            return QueryRecycleBinFolders();

        // Una consulta por disco: la consulta global ("todos los discos") falla entera si un solo disco da error (una unidad
        // desconectada, un USB…), y entonces la papelera aparecía con 0 B aunque tuviera cosas.
        long bytes = 0, items = 0;
        var apiAnswered = false;
        foreach (var drive in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady))
        {
            var info = new ShQueryRbInfo { Size = Marshal.SizeOf<ShQueryRbInfo>() };
            if (SHQueryRecycleBin(drive.RootDirectory.FullName, ref info) == 0)
            {
                apiAnswered = true;
                bytes += info.SizeInBytes;
                items += info.NumItems;
            }
        }

        // Si Windows no contesta o dice "vacía", se comprueba la carpeta de la papelera del usuario: si ahí hay elementos, mandan ellos.
        if (!apiAnswered || items == 0)
        {
            var direct = QueryRecycleBinFolders();
            if (direct.Files > 0 || !apiAnswered)
                return direct;
        }

        return new ScanResult(bytes, (int)items, 1);
    }

    /// <summary>Cuenta la papelera del usuario de la sesión leyendo su carpeta ($Recycle.Bin\SID) en cada disco.</summary>
    internal static ScanResult QueryRecycleBinFolders()
    {
        {
            long bytes = 0;
            var items = 0;
            foreach (var bin in SessionRecycleBins())
            {
                try
                {
                    foreach (var entry in new DirectoryInfo(bin).EnumerateFileSystemInfos())
                    {
                        // Cada elemento borrado son dos entradas: $I… (datos) y $R… (el contenido). Solo el $R pesa.
                        if (entry.Name.StartsWith("$I", StringComparison.OrdinalIgnoreCase))
                        {
                            items++;
                        }
                        else if (!entry.Name.StartsWith("$R", StringComparison.OrdinalIgnoreCase))
                        {
                            continue; // desktop.ini y similares: no son contenido borrado
                        }
                        else if (entry is FileInfo file)
                        {
                            bytes += file.Length;
                        }
                        else if (entry is DirectoryInfo directory)
                        {
                            foreach (var inner in directory.EnumerateFiles("*", Recursive))
                                bytes += inner.Length;
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Sin acceso a esa papelera: no se cuenta.
                }
            }

            return new ScanResult(bytes, items, 1);
        }
    }

    /// <summary>La papelera tal como la cuenta Windows (para comparar en las pruebas).</summary>
    internal static ScanResult QueryRecycleBinApi()
    {
        var info = new ShQueryRbInfo { Size = Marshal.SizeOf<ShQueryRbInfo>() };
        return SHQueryRecycleBin(null, ref info) == 0 ? new ScanResult(info.SizeInBytes, (int)info.NumItems, 1) : new ScanResult(0, 0, 1);
    }

    private static void EmptyRecycleBin()
    {
        if (!UseSessionUserRecycleBin)
            SHEmptyRecycleBin(IntPtr.Zero, null, ShErbNoConfirmation | ShErbNoProgressUi | ShErbNoSound);

        // Si Windows no pudo vaciarla (o la cuenta es otra), se vacía la carpeta del usuario directamente.
        if (UseSessionUserRecycleBin || QueryRecycleBinFolders().Files > 0)
            EmptyRecycleBinFolders();
    }

    /// <summary>Elimina los elementos ($I y $R) de la papelera del usuario de la sesión; no toca desktop.ini ni nada más.</summary>
    private static void EmptyRecycleBinFolders()
    {
        foreach (var bin in SessionRecycleBins())
        {
            try
            {
                foreach (var entry in new DirectoryInfo(bin).EnumerateFileSystemInfos()
                             .Where(e => e.Name.StartsWith("$I", StringComparison.OrdinalIgnoreCase) || e.Name.StartsWith("$R", StringComparison.OrdinalIgnoreCase))
                             .ToList())
                {
                    try
                    {
                        if (entry is DirectoryInfo directory)
                            directory.Delete(recursive: true);
                        else
                            entry.Delete();
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // En uso: se deja.
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Sin acceso.
            }
        }
    }
}
