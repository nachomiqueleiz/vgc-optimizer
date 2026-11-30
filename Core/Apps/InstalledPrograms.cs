using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using WinForge.Core.Platform;

namespace WinForge.Core.Apps;

public enum ProgramKind
{
    /// <summary>Programa clásico (se instala con un instalador y se desinstala con su propio desinstalador).</summary>
    Desktop,

    /// <summary>App de la Microsoft Store (paquete Appx).</summary>
    Store,
}

/// <summary>Cualquier cosa que se puede desinstalar: un programa clásico o una app de la Store.</summary>
/// <param name="Id">Nombre de la clave del registro (clásicos) o nombre completo del paquete (Store).</param>
/// <param name="IsWindowsApp">App de Windows/Microsoft (la pestaña "Apps de Windows").</param>
/// <param name="Warning">Aviso que se enseña antes de desinstalar (componentes que otros programas pueden necesitar).</param>
public sealed record AppEntry(
    ProgramKind Kind,
    string Id,
    string Name,
    string Publisher,
    string Version,
    DateTime? InstallDate,
    long SizeBytes,
    string? UninstallString,
    string? QuietUninstallString,
    bool IsWindowsApp,
    bool Recommended,
    bool CanUninstall,
    string? Warning,
    string? InstallLocation,
    RegistryHive Hive = RegistryHive.LocalMachine,
    RegistryView View = RegistryView.Registry64)
{
    public bool IsStore => Kind == ProgramKind.Store;
}

/// <summary>
/// Programas instalados: lee las mismas claves del registro que "Aplicaciones instaladas" de Windows y lanza el desinstalador
/// propio de cada programa (con su asistente, como si lo hicieras desde Windows). No se eliminan archivos a mano.
/// </summary>
public static class InstalledPrograms
{
    private const string UninstallPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

    // Cosas que otros programas necesitan: se pueden desinstalar, pero se avisa antes.
    private static readonly string[] SharedComponents =
    {
        "Redistributable", "Visual C++", ".NET", "Runtime", "WebView2", "DirectX", "Driver", "Controlador", "Chipset", "Windows SDK",
        "Java", "Vulkan", "OpenAL", "PhysX", "AMD Software", "NVIDIA Graphics", "Intel(R) Graphics",
    };

    // No tiene sentido listarlos o no se pueden quitar sin romper Windows.
    private static readonly string[] HiddenNames =
    {
        "Microsoft Edge Update", "Windows Driver Package", "Update for ", "Security Update for", "Hotfix for ",
    };

    public static List<AppEntry> LoadDesktop()
    {
        var found = new Dictionary<string, AppEntry>(StringComparer.OrdinalIgnoreCase);

        foreach (var (hive, view) in new[]
                 {
                     (RegistryHive.LocalMachine, RegistryView.Registry64),
                     (RegistryHive.LocalMachine, RegistryView.Registry32),
                     (RegistryHive.CurrentUser, RegistryView.Registry64),
                 })
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            using var root = baseKey.OpenSubKey(UninstallPath);
            if (root is null)
                continue;

            foreach (var name in root.GetSubKeyNames())
            {
                using var key = root.OpenSubKey(name);
                var entry = key is null ? null : Read(name, key, hive, view);
                if (entry is null)
                    continue;

                // El mismo programa puede estar en la vista de 32 y de 64 bits.
                found.TryAdd($"{entry.Name}|{entry.Version}", entry);
            }
        }

        return found.Values.OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    private static AppEntry? Read(string keyName, RegistryKey key, RegistryHive hive, RegistryView view)
    {
        var name = (key.GetValue("DisplayName") as string)?.Trim();
        if (string.IsNullOrEmpty(name))
            return null;

        // Componentes del sistema, parches y actualizaciones sueltas: no son "programas" que se desinstalen.
        if (IsOne(key.GetValue("SystemComponent")) || key.GetValue("ParentKeyName") is not null || key.GetValue("ParentDisplayName") is not null)
            return null;

        var release = key.GetValue("ReleaseType") as string;
        if (release is "Update" or "Hotfix" or "Security Update" or "Service Pack" or "Update Rollup")
            return null;

        if (Regex.IsMatch(name, @"^KB\d{6,}") || HiddenNames.Any(h => name.StartsWith(h, StringComparison.OrdinalIgnoreCase)))
            return null;

        var uninstall = (key.GetValue("UninstallString") as string)?.Trim();
        var quiet = (key.GetValue("QuietUninstallString") as string)?.Trim();
        var canUninstall = !string.IsNullOrEmpty(uninstall) && !IsOne(key.GetValue("NoRemove"));
        if (string.IsNullOrEmpty(uninstall) && string.IsNullOrEmpty(quiet))
            return null; // sin desinstalador no se puede hacer nada con él

        var sizeKb = key.GetValue("EstimatedSize") is int kb ? kb : 0;
        var publisher = (key.GetValue("Publisher") as string)?.Trim() ?? string.Empty;
        var warning = SharedComponents.Any(s => name.Contains(s, StringComparison.OrdinalIgnoreCase)) ? "shared" : null;

        // Los programas de Microsoft que son parte del sistema operativo o de Office/Visual Studio siguen siendo "programas".
        return new AppEntry(
            ProgramKind.Desktop, keyName, name, publisher, (key.GetValue("DisplayVersion") as string)?.Trim() ?? string.Empty,
            ParseDate(key.GetValue("InstallDate") as string), sizeKb * 1024L, uninstall, quiet,
            IsWindowsApp: false, Recommended: false, canUninstall, warning,
            (key.GetValue("InstallLocation") as string)?.Trim().Trim('"'), hive, view);
    }

    private static bool IsOne(object? value) => value is int i && i == 1;

    private static DateTime? ParseDate(string? text) =>
        text is { Length: 8 } && DateTime.TryParseExact(text, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;

    // ------------------------------------------------------------ desinstalar

    /// <summary>La línea de comandos del desinstalador. En los MSI, "/I{GUID}" (modificar) se cambia por "/X{GUID}" (desinstalar).</summary>
    public static string BuildCommand(AppEntry app)
    {
        var command = app.UninstallString ?? app.QuietUninstallString ?? throw new InvalidOperationException("No uninstall command.");
        return Regex.Replace(command, @"(?i)(msiexec(?:\.exe)?""?\s+)/I\s*(\{)", "$1/X$2");
    }

    /// <summary>Abre el desinstalador del programa (con su asistente). Devuelve el proceso lanzado.</summary>
    public static Process? StartUninstaller(AppEntry app)
    {
        var command = BuildCommand(app);

        // El asistente debe salir delante y a la vista (no minimizado o escondido detrás de esta app).
        var existing = ForegroundHelper.Prepare();
        Process? started;

        // Juegos de Steam, Epic… se desinstalan con una dirección ("steam://uninstall/730"): la abre el programa asociado.
        if (Regex.IsMatch(command, @"^[A-Za-z][A-Za-z0-9+.\-]*://"))
        {
            started = Process.Start(new ProcessStartInfo(command) { UseShellExecute = true });
        }
        else
        {
            // cmd interpreta bien las líneas con comillas y argumentos; la ventana del propio desinstalador sí se ve.
            started = Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"{command}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            });
        }

        _ = ForegroundHelper.WatchAsync(existing);
        return started;
    }

    /// <summary>true mientras el programa sigue figurando como instalado (su clave de desinstalación existe).</summary>
    public static bool IsStillInstalled(AppEntry app)
    {
        if (app.Kind != ProgramKind.Desktop)
            return true;

        using var baseKey = RegistryKey.OpenBaseKey(app.Hive, app.View);
        using var key = baseKey.OpenSubKey($@"{UninstallPath}\{app.Id}");
        return key is not null;
    }
}
