using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using Microsoft.VisualBasic.FileIO;
using Microsoft.Win32;
using WinForge.Core.Common;
using WinForge.Core.Platform;
using WinForge.Services;

namespace WinForge.Core.Apps;

public enum LeftoverKind
{
    Folder,
    RegistryKey,
}

/// <summary>Algo que un programa dejó atrás tras desinstalarse: una carpeta o una clave del registro.</summary>
public sealed record Leftover(LeftoverKind Kind, string Path, long Bytes, int Files);

/// <summary>
/// Busca los restos de un programa ya desinstalado: carpetas (Program Files, ProgramData, AppData…) y claves de registro cuyo nombre es
/// EXACTAMENTE el del programa. Es conservador a propósito: nunca se tocan carpetas compartidas ni de otro programa instalado.
/// Quitar una carpeta la manda a la Papelera de reciclaje y quitar una clave guarda antes una copia .reg: todo se puede deshacer.
/// </summary>
public static class LeftoverScanner
{
    // Nombres demasiado genéricos: nunca se consideran restos de un programa aunque coincidan.
    private static readonly HashSet<string> Generic = new(StringComparer.OrdinalIgnoreCase)
    {
        "microsoft", "windows", "google", "common files", "windowsapps", "temp", "packages", "programs", "apple", "intel", "amd", "nvidia",
        "adobe", "oracle", "java", "microsoft corporation", "windows nt", "windowspowershell", "internet explorer", "reference assemblies",
        "modifiablewindowsapps", "systemapps", "dotnet", "classes", "policies", "wow6432node", "software", "uninstall",
    };

    public static string BackupFolder => System.IO.Path.Combine(SettingsService.DataDirectory, "backups", "leftovers");

    /// <summary>Todos los nombres con los que se puede llamar una carpeta o clave de este programa (sin versión ni «(x64)»).</summary>
    private static HashSet<string> NamesOf(AppEntry entry)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        void Add(string? text)
        {
            var key = Key(text);
            if (key.Length >= 4 && !Generic.Contains(text ?? string.Empty) && !Generic.Contains(key))
                names.Add(key);
        }

        var cleaned = Regex.Replace(entry.Name, @"\s*[\(\[]?\b(x64|x86|64-bit|32-bit|64 bit|32 bit)\b[\)\]]?", string.Empty, RegexOptions.IgnoreCase);
        cleaned = Regex.Replace(cleaned, @"\s+v?\d+([.\-]\d+)*$", string.Empty).Trim();
        Add(entry.Name);
        Add(cleaned);

        if (!string.IsNullOrWhiteSpace(entry.InstallLocation))
            Add(System.IO.Path.GetFileName(entry.InstallLocation.TrimEnd('\\', '/')));

        return names;
    }

    private static string Key(string? text) => Regex.Replace((text ?? string.Empty).ToLowerInvariant(), @"[^a-z0-9]", string.Empty);

    public static List<Leftover> Scan(AppEntry entry, IEnumerable<AppEntry> stillInstalled)
    {
        var names = NamesOf(entry);
        var found = new List<Leftover>();
        if (names.Count == 0)
            return found;

        // Carpetas de otros programas que siguen instalados: jamás se proponen.
        var protectedFolders = stillInstalled
            .Where(e => !string.IsNullOrWhiteSpace(e.InstallLocation))
            .Select(e => e.InstallLocation!.TrimEnd('\\', '/'))
            .ToList();

        var runningFolders = RunningFolders();

        foreach (var root in FolderRoots())
        {
            IEnumerable<string> children;
            try
            {
                children = Directory.EnumerateDirectories(root).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var folder in children)
            {
                if (!names.Contains(Key(System.IO.Path.GetFileName(folder))))
                    continue;

                if (protectedFolders.Any(p => folder.Equals(p, StringComparison.OrdinalIgnoreCase) || p.StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase))
                    || runningFolders.Any(r => r.StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase)))
                    continue;

                var (bytes, files) = Measure(folder);
                found.Add(new Leftover(LeftoverKind.Folder, folder, bytes, files));
            }
        }

        foreach (var (hive, view, path, label) in RegistryRoots())
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var parent = baseKey.OpenSubKey(path);
                if (parent is null)
                    continue;

                foreach (var name in parent.GetSubKeyNames())
                {
                    if (names.Contains(Key(name)))
                        found.Add(new Leftover(LeftoverKind.RegistryKey, $@"{label}\{path}\{name}", 0, 0));
                }
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
            {
                // Clave no accesible: se salta.
            }
        }

        return found;
    }

    private static IEnumerable<string> FolderRoots()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        yield return local;
        yield return System.IO.Path.Combine(local, "Programs");
        yield return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Microsoft\Windows\Start Menu\Programs");
        yield return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"Microsoft\Windows\Start Menu\Programs");
    }

    private static IEnumerable<(RegistryHive Hive, RegistryView View, string Path, string Label)> RegistryRoots()
    {
        yield return (RegistryHive.CurrentUser, RegistryView.Registry64, "Software", "HKCU");
        yield return (RegistryHive.LocalMachine, RegistryView.Registry64, "SOFTWARE", "HKLM");
        yield return (RegistryHive.LocalMachine, RegistryView.Registry64, @"SOFTWARE\WOW6432Node", "HKLM");
    }

    private static List<string> RunningFolders()
    {
        var folders = new List<string>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    if (process.MainModule?.FileName is { Length: > 0 } file)
                        folders.Add(file);
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException)
                {
                    // Proceso protegido: no se puede leer su ruta.
                }
            }
        }

        return folders;
    }

    private static (long Bytes, int Files) Measure(string folder)
    {
        long bytes = 0;
        var files = 0;
        try
        {
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }))
            {
                bytes += file.Length;
                files++;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Se devuelve lo medido hasta aquí.
        }

        return (bytes, files);
    }

    // ------------------------------------------------------------------ quitar

    /// <summary>Manda la carpeta a la Papelera de reciclaje (se puede recuperar desde ahí). Devuelve un mensaje de error o null.</summary>
    public static string? RemoveFolder(string folder)
    {
        try
        {
            if (!Directory.Exists(folder))
                return null;

            FileSystem.DeleteDirectory(folder, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            return ex.Message;
        }
    }

    /// <summary>Guarda una copia .reg de la clave y después la borra. Devuelve un mensaje de error o null.</summary>
    public static string? RemoveRegistryKey(string key, string appName)
    {
        try
        {
            Directory.CreateDirectory(BackupFolder);
            var safe = Regex.Replace(appName, @"[^A-Za-z0-9._-]", "_");
            var file = System.IO.Path.Combine(BackupFolder, $"{safe}-{DateTime.Now:yyyyMMdd-HHmmss}-{Math.Abs(key.GetHashCode()):x}.reg");

            var export = ProcessRunner.Run(ProcessRunner.System32("reg.exe"), new[] { "export", key, file, "/y" }, 30000);
            if (!export.Success)
                return export.Output;

            var delete = ProcessRunner.Run(ProcessRunner.System32("reg.exe"), new[] { "delete", key, "/f" }, 30000);
            return delete.Success ? null : delete.Output;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex.Message;
        }
    }
}
