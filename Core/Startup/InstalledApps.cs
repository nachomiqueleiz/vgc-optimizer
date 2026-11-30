using System.IO;
using System.Text;
using WinForge.Core.Common;

namespace WinForge.Core.Startup;

/// <summary>Un programa que se puede añadir al inicio: lo que Windows muestra en el menú Inicio, o un .exe elegido a mano.</summary>
public sealed record InstalledApp(string Name, string Command, string? ExePath, bool IsStoreApp);

/// <summary>
/// Lista de programas instalados tal como aparecen en el menú Inicio: accesos directos clásicos (se resuelve el .exe real y
/// sus argumentos) y apps de la Microsoft Store (se lanzan con explorer.exe shell:AppsFolder\…).
/// </summary>
public static class InstalledApps
{
    private static readonly string[] IgnoredWords =
    {
        "uninstall", "desinstal", "readme", "léeme", "leeme", "license", "licencia", "documentation", "documentación",
        "website", "sitio web", "help", "ayuda", "manual", "release notes", "notas de la versión",
    };

    public static List<InstalledApp> Load()
    {
        var apps = new Dictionary<string, InstalledApp>(StringComparer.OrdinalIgnoreCase);

        foreach (var app in LoadShortcuts())
            apps.TryAdd(app.ExePath ?? app.Command, app);

        try
        {
            foreach (var app in LoadStoreApps())
                apps.TryAdd(app.Command, app);
        }
        catch (Exception)
        {
            // Sin PowerShell o sin apps de la Store: la lista de programas clásicos sigue siendo válida.
        }

        return apps.Values.OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>Crea la entrada para un .exe elegido a mano.</summary>
    public static InstalledApp FromExecutable(string exePath)
    {
        var name = Path.GetFileNameWithoutExtension(exePath);
        try
        {
            var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(exePath);
            if (!string.IsNullOrWhiteSpace(info.FileDescription))
                name = info.FileDescription.Trim();
            else if (!string.IsNullOrWhiteSpace(info.ProductName))
                name = info.ProductName.Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Sin metadatos: se usa el nombre del archivo.
        }

        return new InstalledApp(name, Quote(exePath), exePath, IsStoreApp: false);
    }

    // ------------------------------------------------------------ clásicos

    private static IEnumerable<InstalledApp> LoadShortcuts()
    {
        var roots = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), "Programs"),
        };

        var type = Type.GetTypeFromProgID("WScript.Shell");
        if (type is null)
            yield break;

        dynamic shell = Activator.CreateInstance(type)!;

        foreach (var root in roots.Where(Directory.Exists))
        {
            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(root, "*.lnk", SearchOption.AllDirectories).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var file in files)
            {
                var name = Path.GetFileNameWithoutExtension(file);
                if (IgnoredWords.Any(w => name.Contains(w, StringComparison.OrdinalIgnoreCase)))
                    continue;

                string target, arguments;
                try
                {
                    dynamic link = shell.CreateShortcut(file);
                    target = link.TargetPath ?? string.Empty;
                    arguments = link.Arguments ?? string.Empty;
                }
                catch (Exception)
                {
                    continue;
                }

                // Solo programas reales: ni carpetas, ni páginas web, ni accesos "anunciados" de Windows Installer sin destino.
                if (target.Length == 0 || !target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(target))
                    continue;

                // Los accesos a paneles del sistema (control.exe /name …) no son programas.
                if (Path.GetFileName(target).Equals("control.exe", StringComparison.OrdinalIgnoreCase))
                    continue;

                var command = arguments.Length > 0 ? $"{Quote(target)} {arguments}" : Quote(target);
                yield return new InstalledApp(name, command, target, IsStoreApp: false);
            }
        }
    }

    // --------------------------------------------------------------- Store

    private static IEnumerable<InstalledApp> LoadStoreApps()
    {
        // Cada línea va en Base64 (UTF-8) para que los nombres con acentos o caracteres especiales lleguen intactos.
        var result = ProcessRunner.RunPowerShell(
            "Get-StartApps | Where-Object { $_.AppID -like '*!*' } | ForEach-Object { [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($_.Name + '|' + $_.AppID)) }",
            timeoutMs: 30000);

        if (!result.Success)
            yield break;

        foreach (var line in result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string text;
            try
            {
                text = Encoding.UTF8.GetString(Convert.FromBase64String(line));
            }
            catch (FormatException)
            {
                continue;
            }

            var separator = text.LastIndexOf('|');
            if (separator <= 0)
                continue;

            var name = text[..separator];
            var appId = text[(separator + 1)..];
            yield return new InstalledApp(name, $"explorer.exe shell:AppsFolder\\{appId}", null, IsStoreApp: true);
        }
    }

    private static string Quote(string path) => $"\"{path}\"";
}
