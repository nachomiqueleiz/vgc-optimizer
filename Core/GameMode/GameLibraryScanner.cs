using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace WinForge.Core.GameMode;

/// <summary>Un juego instalado encontrado en una tienda, con el nombre de proceso que hay que vigilar.</summary>
public sealed record InstalledGame(string Title, string Store, string ProcessName, string ExePath);

/// <summary>
/// Busca los juegos instalados leyendo los ficheros que las propias tiendas dejan en el disco (Steam, Epic, GOG) y comprobando los
/// juegos que no usan tienda clásica (Roblox, Minecraft). Nada se instala ni se modifica: solo se lee.
/// </summary>
public static class GameLibraryScanner
{
    // Ejecutables que nunca son el juego.
    private static readonly string[] Ignored =
    {
        "unins", "crash", "report", "setup", "install", "redist", "vcredist", "dxsetup", "dotnet", "easyanticheat", "beservice", "battleye",
        "launcher", "updater", "helper", "webhelper", "cefsub", "benchmark", "editor", "tool", "uninst", "support", "eac", "anticheat",
        "server", "hlds", "protected", "viewer", "sdk", "dedicated", "crashpad", "diagnostic", "config", "settings", "wallpaper",
        "bootstrap", "edit", "vconsole", "mdl", "hltv", "vrad", "vvis", "vbsp", "vtex", "hammer", "bspzip", "glview", "vice", "demoinfo", "faceposer", "dmxconvert",
    };

    // Aplicaciones que Steam instala pero no son juegos: añadirlas activaría el Modo Juego cada vez que se abren.
    private static readonly string[] NotGames = { "Steamworks", "Proton", "Steam Linux Runtime", "Wallpaper Engine", "SteamVR", "Source SDK", "Dedicated Server", "Soundtrack", "Blender", "Aseprite" };

    private static readonly string[] KnownMain = { "cs2", "gmod", "hl2", "hl", "csgo", "dota2", "left4dead2", "portal2", "tf_win64", "tf2" };

    public static List<InstalledGame> Scan()
    {
        var found = new List<InstalledGame>();
        Safe(() => found.AddRange(Steam()));
        Safe(() => found.AddRange(Epic()));
        Safe(() => found.AddRange(Gog()));
        Safe(() => found.AddRange(Others()));

        return found
            .GroupBy(g => g.ProcessName, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderBy(g => g.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private static void Safe(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or System.Security.SecurityException or InvalidOperationException)
        {
            // Una tienda ilegible no impide encontrar las demás.
        }
    }

    // ------------------------------------------------------------------ Steam

    private static IEnumerable<InstalledGame> Steam()
    {
        string? steamPath = null;
        using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam"))
            steamPath = key?.GetValue("SteamPath") as string;

        if (string.IsNullOrWhiteSpace(steamPath))
            yield break;

        var libraries = new List<string> { steamPath.Replace('/', '\\') };
        var vdf = Path.Combine(libraries[0], "steamapps", "libraryfolders.vdf");
        if (File.Exists(vdf))
        {
            foreach (Match match in Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s+\"([^\"]+)\""))
                libraries.Add(match.Groups[1].Value.Replace("\\\\", "\\"));
        }

        foreach (var library in libraries.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var apps = Path.Combine(library, "steamapps");
            if (!Directory.Exists(apps))
                continue;

            foreach (var manifest in Directory.EnumerateFiles(apps, "appmanifest_*.acf"))
            {
                var text = File.ReadAllText(manifest);
                var name = Regex.Match(text, "\"name\"\\s+\"([^\"]+)\"").Groups[1].Value;
                var dir = Regex.Match(text, "\"installdir\"\\s+\"([^\"]+)\"").Groups[1].Value;
                if (name.Length == 0 || dir.Length == 0)
                    continue;

                var folder = Path.Combine(apps, "common", dir);
                var exe = GuessMainExe(folder);
                if (exe is not null && !NotGames.Any(word => name.Contains(word, StringComparison.OrdinalIgnoreCase)))
                    yield return new InstalledGame(name, "Steam", Path.GetFileNameWithoutExtension(exe), exe);
            }
        }
    }

    // ------------------------------------------------------------------ Epic Games

    private static IEnumerable<InstalledGame> Epic()
    {
        var manifests = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Epic", "EpicGamesLauncher", "Data", "Manifests");
        if (!Directory.Exists(manifests))
            yield break;

        foreach (var file in Directory.EnumerateFiles(manifests, "*.item"))
        {
            using var document = JsonDocument.Parse(File.ReadAllText(file));
            var root = document.RootElement;
            var title = root.TryGetProperty("DisplayName", out var t) ? t.GetString() : null;
            var location = root.TryGetProperty("InstallLocation", out var l) ? l.GetString() : null;
            var launch = root.TryGetProperty("LaunchExecutable", out var e) ? e.GetString() : null;
            if (string.IsNullOrEmpty(title) || string.IsNullOrEmpty(location) || string.IsNullOrEmpty(launch))
                continue;

            var exe = Path.Combine(location, launch);
            if (File.Exists(exe))
                yield return new InstalledGame(title, "Epic Games", Path.GetFileNameWithoutExtension(exe), exe);
        }
    }

    // ------------------------------------------------------------------ GOG Galaxy

    private static IEnumerable<InstalledGame> Gog()
    {
        using var games = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\GOG.com\Games");
        if (games is null)
            yield break;

        foreach (var id in games.GetSubKeyNames())
        {
            using var game = games.OpenSubKey(id);
            var title = game?.GetValue("gameName") as string;
            var exe = game?.GetValue("exe") as string;
            if (!string.IsNullOrEmpty(title) && !string.IsNullOrEmpty(exe) && File.Exists(exe))
                yield return new InstalledGame(title, "GOG", Path.GetFileNameWithoutExtension(exe), exe);
        }
    }

    // ------------------------------------------------------------------ otros

    private static IEnumerable<InstalledGame> Others()
    {
        var roblox = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Roblox", "Versions");
        if (Directory.Exists(roblox))
        {
            var exe = Directory.EnumerateFiles(roblox, "RobloxPlayerBeta.exe", SearchOption.AllDirectories).FirstOrDefault();
            if (exe is not null)
                yield return new InstalledGame("Roblox", "Roblox", "RobloxPlayerBeta", exe);
        }

        var minecraftJava = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".minecraft");
        if (Directory.Exists(minecraftJava))
            yield return new InstalledGame("Minecraft (Java)", "Minecraft", "javaw", string.Empty);

        var windowsApps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps");
        if (Directory.Exists(windowsApps))
        {
            string[] bedrock;
            try
            {
                bedrock = Directory.GetDirectories(windowsApps, "Microsoft.MinecraftUWP*");
            }
            catch (UnauthorizedAccessException)
            {
                bedrock = Array.Empty<string>();
            }

            if (bedrock.Length > 0)
                yield return new InstalledGame("Minecraft (Bedrock)", "Xbox", "Minecraft.Windows", string.Empty);
        }
    }

    // ------------------------------------------------------------------ utilidades

    /// <summary>El ejecutable más probable del juego: el .exe más grande de la carpeta (hasta 4 niveles: los juegos de Unreal guardan el ejecutable real en «Binaries\Win64») que no sea un instalador o launcher.</summary>
    private static string? GuessMainExe(string folder)
    {
        if (!Directory.Exists(folder))
            return null;

        var candidates = Directory.EnumerateFiles(folder, "*.exe", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 4, IgnoreInaccessible = true })
            .Select(path => new FileInfo(path))
            .Where(file => !Ignored.Any(word => file.Name.Contains(word, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        // Los motores conocidos (Source…) tienen un ejecutable de juego reconocible; si no, el .exe más grande suele ser el juego.
        var known = candidates.FirstOrDefault(file => KnownMain.Contains(Path.GetFileNameWithoutExtension(file.Name), StringComparer.OrdinalIgnoreCase));
        return (known ?? candidates.OrderByDescending(file => file.Length).FirstOrDefault())?.FullName;
    }
}
