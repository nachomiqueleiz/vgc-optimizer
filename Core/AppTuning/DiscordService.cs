using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using WinForge.Core.Common;
using WinForge.Services;

namespace WinForge.Core.AppTuning;

/// <summary>Una instalación de Discord encontrada en este equipo (estable, PTB o Canary).</summary>
public sealed record DiscordInstall(string Branch, string Folder, string ProcessName, string ResourcesPath, string SettingsPath)
{
    public string AppFolderName => new DirectoryInfo(Directory.GetParent(ResourcesPath)!.FullName).Name;

    /// <summary>Vencord parchea Discord renombrando «app.asar» a «_app.asar»: ese archivo existe solo si está parcheado (el mismo criterio que usa su instalador).</summary>
    public bool IsPatched => File.Exists(Path.Combine(ResourcesPath, "_app.asar"));
}

/// <summary>
/// Ajustes de Discord y Vencord. Los ajustes se editan en el JSON del propio Discord (con copia previa y botón de restaurar). Vencord se
/// instala con su instalador oficial de línea de comandos, descargado de su repositorio de GitHub y comprobado con la suma SHA-256 que
/// publica GitHub. Tras instalar o reparar, se copia encima el Vencord que trae la app (con el plugin StreamFullscreen, que permite poner
/// en pantalla completa las transmisiones de canales de escenario) y se activa el plugin. Modificar el cliente de Discord va contra sus
/// Términos de Servicio: la interfaz lo avisa antes.
/// </summary>
public static class DiscordService
{
    private static readonly (string Branch, string Dir, string Process, string Data)[] Branches =
    {
        ("stable", "Discord", "Discord", "discord"),
        ("ptb", "DiscordPTB", "DiscordPTB", "discordptb"),
        ("canary", "DiscordCanary", "DiscordCanary", "discordcanary"),
    };

    private const string HwKey = "enableHardwareAcceleration";

    public static string CliPath => Path.Combine(SettingsService.DataDirectory, "tools", "VencordInstallerCli.exe");
    public static string BackupFolder => Path.Combine(SettingsService.DataDirectory, "backups", "apps");

    public static List<DiscordInstall> Find()
    {
        var found = new List<DiscordInstall>();
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

        foreach (var (branch, dir, process, data) in Branches)
        {
            var folder = Path.Combine(local, dir);
            if (!Directory.Exists(folder))
                continue;

            // La carpeta «app-X.Y.Z» más reciente (el mismo criterio que usa el instalador de Vencord).
            var resources = Directory.EnumerateDirectories(folder, "app-*")
                .Select(app => Path.Combine(app, "resources"))
                .Where(Directory.Exists)
                .OrderByDescending(path => path, StringComparer.Ordinal)
                .FirstOrDefault();

            if (resources is not null)
                found.Add(new DiscordInstall(branch, folder, process, resources, Path.Combine(roaming, data, "settings.json")));
        }

        return found;
    }

    public static bool IsRunning(DiscordInstall install)
    {
        var processes = Process.GetProcessesByName(install.ProcessName);
        foreach (var process in processes)
            process.Dispose();

        return processes.Length > 0;
    }

    /// <summary>Cierra Discord con educación (cierra su ventana) y, si no se cierra en unos segundos, termina sus procesos.</summary>
    public static async Task CloseAsync(DiscordInstall install)
    {
        foreach (var process in Process.GetProcessesByName(install.ProcessName))
        {
            using (process)
            {
                try { process.CloseMainWindow(); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
        }

        for (var i = 0; i < 16 && IsRunning(install); i++)
            await Task.Delay(250);

        foreach (var process in Process.GetProcessesByName(install.ProcessName))
        {
            using (process)
            {
                try { process.Kill(entireProcessTree: true); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
        }

        for (var i = 0; i < 20 && IsRunning(install); i++)
            await Task.Delay(250);
    }

    public static void Start(DiscordInstall install)
    {
        var update = Path.Combine(install.Folder, "Update.exe");
        if (File.Exists(update))
            Process.Start(new ProcessStartInfo(update, $"--processStart {install.ProcessName}.exe") { UseShellExecute = false });
    }

    // ------------------------------------------------------------------ aceleración por hardware

    private static string OriginalKey(DiscordInstall install) => $"Discord.{install.Branch}.HwAccel";

    /// <summary>Valor actual (Discord la usa por defecto cuando el ajuste no existe).</summary>
    public static bool ReadHardwareAcceleration(DiscordInstall install)
    {
        try
        {
            if (!File.Exists(install.SettingsPath))
                return true;

            return JsonNode.Parse(File.ReadAllText(install.SettingsPath))?[HwKey]?.GetValue<bool>() ?? true;
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    public static bool HasOriginal(DiscordInstall install) => OriginalStore.Has(OriginalKey(install));

    /// <summary>Cambia el ajuste con Discord CERRADO (si no, Discord lo pisa al cerrar). Guarda el valor original y una copia del archivo la primera vez.</summary>
    public static void SetHardwareAcceleration(DiscordInstall install, bool enabled)
    {
        if (!File.Exists(install.SettingsPath))
            throw new FileNotFoundException(install.SettingsPath);

        var text = File.ReadAllText(install.SettingsPath);
        var root = JsonNode.Parse(text) as JsonObject ?? throw new JsonException("settings.json is not an object");

        if (!OriginalStore.Has(OriginalKey(install)))
        {
            Directory.CreateDirectory(BackupFolder);
            File.WriteAllText(Path.Combine(BackupFolder, $"discord-{install.Branch}-settings-{DateTime.Now:yyyyMMdd-HHmmss}.json"), text);
            OriginalStore.Set(OriginalKey(install), root[HwKey] is JsonNode current ? current.GetValue<bool>().ToString() : "absent");
        }

        root[HwKey] = enabled;
        File.WriteAllText(install.SettingsPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>Devuelve el ajuste a como estaba antes de tocarlo (solo esa clave: no se pisan las demás opciones de Discord).</summary>
    public static void RestoreHardwareAcceleration(DiscordInstall install)
    {
        if (!OriginalStore.TryGet(OriginalKey(install), out var original))
            return;

        var root = JsonNode.Parse(File.ReadAllText(install.SettingsPath)) as JsonObject ?? throw new JsonException("settings.json is not an object");
        if (original == "absent")
            root.Remove(HwKey);
        else
            root[HwKey] = bool.Parse(original);

        File.WriteAllText(install.SettingsPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        OriginalStore.Remove(OriginalKey(install));
    }

    // ------------------------------------------------------------------ Vencord

    public sealed record CliRelease(string Tag, string Url, long Size, string Sha256);

    public static bool CliInstalled => File.Exists(CliPath);

    /// <summary>La última versión del instalador de Vencord según GitHub (con la suma SHA-256 que GitHub calcula del archivo).</summary>
    public static async Task<CliRelease> LatestCliAsync()
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("VGC-Optimizer");
        var json = await http.GetStringAsync("https://api.github.com/repos/Vencord/Installer/releases/latest");
        using var document = JsonDocument.Parse(json);
        var tag = document.RootElement.GetProperty("tag_name").GetString() ?? string.Empty;

        foreach (var asset in document.RootElement.GetProperty("assets").EnumerateArray())
        {
            if (asset.GetProperty("name").GetString() != "VencordInstallerCli.exe")
                continue;

            var digest = asset.TryGetProperty("digest", out var d) ? d.GetString() ?? string.Empty : string.Empty;
            return new CliRelease(tag, asset.GetProperty("browser_download_url").GetString() ?? string.Empty,
                asset.GetProperty("size").GetInt64(), digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? digest[7..] : string.Empty);
        }

        throw new InvalidOperationException("VencordInstallerCli.exe was not found in the latest release.");
    }

    /// <summary>Descarga el instalador y comprueba su SHA-256 contra el que publica GitHub; si no coincide (o no hay), no se usa.</summary>
    public static async Task DownloadCliAsync(CliRelease release)
    {
        if (release.Sha256.Length == 0)
            throw new InvalidOperationException("GitHub did not publish a checksum for the installer.");

        Directory.CreateDirectory(Path.GetDirectoryName(CliPath)!);
        var temp = CliPath + ".download";

        Exception? last = null;
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
                http.DefaultRequestHeaders.UserAgent.ParseAdd("VGC-Optimizer");
                await using (var source = await http.GetStreamAsync(release.Url))
                await using (var target = File.Create(temp))
                    await source.CopyToAsync(target);

                string hash;
                await using (var stream = File.OpenRead(temp))
                    hash = Convert.ToHexString(await SHA256.HashDataAsync(stream));

                if (!hash.Equals(release.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    File.Delete(temp);
                    throw new InvalidOperationException("The downloaded installer does not match the checksum published by GitHub; it was deleted.");
                }

                File.Move(temp, CliPath, overwrite: true);
                return;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
            {
                last = ex;
                await Task.Delay(1500);
            }
        }

        throw new InvalidOperationException(last?.Message ?? "Download failed.");
    }

    /// <summary>Lanza el instalador de Vencord con una de sus acciones (install, repair, uninstall) sobre una rama de Discord.</summary>
    public static ProcessResult RunCli(string action, DiscordInstall install) =>
        ProcessRunner.Run(CliPath, new[] { "-" + action, "-branch", install.Branch }, 300000, Encoding.UTF8);

    // ------------------------------------------------------------------ Vencord con nuestros plugins

    private const string BundlePrefix = "VencordBundle/";
    private const string PluginName = "StreamFullscreen";

    /// <summary>Datos de Vencord (los mismos para estable, PTB y Canary): %AppData%\Vencord.</summary>
    public static string VencordDataDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Vencord");
    private static string VencordDistDir => Path.Combine(VencordDataDir, "dist");
    private static string BundleMarker => Path.Combine(VencordDistDir, "vgc-bundle.txt");

    private static readonly Lazy<string> LazyBundleId = new(ComputeBundleId);

    private static string[] BundleResources() =>
        typeof(DiscordService).Assembly.GetManifestResourceNames()
            .Where(name => name.StartsWith(BundlePrefix, StringComparison.Ordinal))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

    /// <summary>true si esta versión de la app trae el Vencord con plugins incrustado.</summary>
    public static bool HasBundle => BundleResources().Length > 0;

    /// <summary>Huella del contenido incrustado: cambia sola cuando se recompila el bundle.</summary>
    public static string BundleId => LazyBundleId.Value;

    /// <summary>true si el Vencord que hay en disco ya es el que trae esta versión de la app.</summary>
    public static bool BundleCurrent
    {
        get
        {
            try
            {
                return File.Exists(BundleMarker) && File.ReadAllText(BundleMarker).Trim() == BundleId;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    private static string ComputeBundleId()
    {
        using var sha = SHA256.Create();
        var assembly = typeof(DiscordService).Assembly;
        foreach (var name in BundleResources())
        {
            using var stream = assembly.GetManifestResourceStream(name)!;
            sha.TransformBlock(Encoding.UTF8.GetBytes(name), 0, Encoding.UTF8.GetByteCount(name), null, 0);
            var buffer = new byte[81920];
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                sha.TransformBlock(buffer, 0, read, null, 0);
        }

        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return Convert.ToHexString(sha.Hash!)[..16];
    }

    /// <summary>
    /// Se llama con Discord cerrado y justo después de que el instalador oficial dejara su Vencord en %AppData%\Vencord\dist:
    /// copia encima el Vencord que trae la app (con el plugin de pantalla completa) y activa el plugin.
    /// </summary>
    public static void ApplyBundle()
    {
        var names = BundleResources();
        if (names.Length == 0)
            return;

        Directory.CreateDirectory(VencordDistDir);
        var assembly = typeof(DiscordService).Assembly;
        foreach (var name in names)
        {
            var target = Path.Combine(VencordDistDir, name[BundlePrefix.Length..]);
            using var source = assembly.GetManifestResourceStream(name)!;
            using var file = File.Create(target);
            source.CopyTo(file);
        }

        // Los mapas de origen del Vencord oficial ya no corresponden al código nuevo.
        foreach (var map in Directory.EnumerateFiles(VencordDistDir, "*.map"))
            File.Delete(map);

        var package = Path.Combine(VencordDistDir, "package.json");
        if (!File.Exists(package))
            File.WriteAllText(package, "{}");

        EnablePlugin();
        File.WriteAllText(BundleMarker, BundleId);
    }

    /// <summary>
    /// Activa el plugin en los ajustes de Vencord sin tocar el resto (los plugins y opciones que ya tenía el usuario se conservan).
    /// Si el usuario ya lo había desactivado a mano, se respeta. Se apaga la actualización propia de Vencord: reemplazaría
    /// este build por el oficial y el plugin desaparecería (las actualizaciones las trae esta app).
    /// </summary>
    private static void EnablePlugin()
    {
        var folder = Path.Combine(VencordDataDir, "settings");
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, "settings.json");

        var root = new JsonObject();
        if (File.Exists(file))
        {
            var text = File.ReadAllText(file);
            root = JsonNode.Parse(text) as JsonObject ?? throw new JsonException("Vencord settings.json is not an object");

            Directory.CreateDirectory(BackupFolder);
            if (!Directory.EnumerateFiles(BackupFolder, "vencord-settings-*.json").Any())
                File.WriteAllText(Path.Combine(BackupFolder, $"vencord-settings-{DateTime.Now:yyyyMMdd-HHmmss}.json"), text);
        }

        root["autoUpdate"] = false;
        root["autoUpdateNotification"] = false;

        var plugins = root["plugins"] as JsonObject;
        if (plugins is null)
        {
            plugins = new JsonObject();
            root["plugins"] = plugins;
        }

        if (!plugins.ContainsKey(PluginName))
            plugins[PluginName] = new JsonObject { ["enabled"] = true };

        File.WriteAllText(file, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }
}
