using System.IO;

namespace WinForge.Core.Disk;

/// <summary>Rutas que la app nunca envía a la papelera: borrarlas puede romper Windows o programas instalados.</summary>
public static class PathSafety
{
    public static bool IsProtected(string path)
    {
        var full = Path.GetFullPath(path).TrimEnd('\\');

        // Una raíz de unidad (C:) o las carpetas que cuelgan directamente de ella y son del sistema.
        if (Path.GetPathRoot(full)?.TrimEnd('\\').Equals(full, StringComparison.OrdinalIgnoreCase) == true)
            return true;

        var windows = Folder(Environment.SpecialFolder.Windows);
        var protectedRoots = new[]
        {
            windows,
            Folder(Environment.SpecialFolder.ProgramFiles),
            Folder(Environment.SpecialFolder.ProgramFilesX86),
            Folder(Environment.SpecialFolder.CommonApplicationData),
            Folder(Environment.SpecialFolder.UserProfile),
            Path.Combine(Path.GetPathRoot(windows) ?? @"C:\", "Users"),
            Path.Combine(Path.GetPathRoot(windows) ?? @"C:\", "System Volume Information"),
            Path.Combine(Path.GetPathRoot(windows) ?? @"C:\", "$Recycle.Bin"),
            Path.Combine(Path.GetPathRoot(windows) ?? @"C:\", "Recovery"),
            Path.Combine(Path.GetPathRoot(windows) ?? @"C:\", "Boot"),
        };

        foreach (var root in protectedRoots.Where(r => r.Length > 0))
        {
            // La propia carpeta protegida no se puede borrar; lo de dentro de Windows y Archivos de programa tampoco.
            if (full.Equals(root, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return IsInside(full, windows)
               || IsInside(full, Folder(Environment.SpecialFolder.ProgramFiles))
               || IsInside(full, Folder(Environment.SpecialFolder.ProgramFilesX86));
    }

    private static string Folder(Environment.SpecialFolder folder) => Environment.GetFolderPath(folder).TrimEnd('\\');

    private static bool IsInside(string path, string folder) =>
        folder.Length > 0 && path.StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase);
}
