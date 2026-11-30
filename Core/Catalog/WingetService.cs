using System.Text;
using System.Text.RegularExpressions;
using WinForge.Core.Common;

namespace WinForge.Core.Catalog;

public sealed record WingetResult(bool Success, bool AlreadyInstalled, int ExitCode, string Output);

/// <summary>
/// Instala y actualiza programas con winget, el gestor de paquetes oficial de Microsoft (viene con Windows 10/11). Cada programa se
/// descarga del repositorio de winget con su instalador oficial y su suma de comprobación verificada por winget.
/// </summary>
public static class WingetService
{
    // Códigos de salida de winget que significan «ya está / no hay nada que hacer»: no son un fallo.
    private const int AlreadyInstalled = unchecked((int)0x8A150061);
    private const int NoApplicableUpgrade = unchecked((int)0x8A15002B);

    private static readonly Encoding Utf8 = new UTF8Encoding(false);

    public static bool IsAvailable()
    {
        try
        {
            return ProcessRunner.Run("winget.exe", new[] { "--version" }, 20000, Utf8).Success;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>De los programas dados, cuáles están ya instalados (lee «winget list» y busca cada id como palabra completa).</summary>
    public static HashSet<string> InstalledAmong(IEnumerable<CatalogApp> apps)
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = ProcessRunner.Run("winget.exe", new[] { "list", "--accept-source-agreements", "--disable-interactivity" }, 120000, Utf8);
        if (string.IsNullOrWhiteSpace(result.StdOut))
            return found;

        var text = result.StdOut;
        foreach (var app in apps)
        {
            // Por id (lo habitual) o, para programas de la Store que winget lista con otro id, por el nombre al principio de la línea.
            if (Regex.IsMatch(text, @"(?<![\w.+\-])" + Regex.Escape(app.Id) + @"(?![\w.+\-])", RegexOptions.IgnoreCase)
                || (app.Name.Length >= 5 && Regex.IsMatch(text, @"^" + Regex.Escape(app.Name) + @"\s{2,}", RegexOptions.IgnoreCase | RegexOptions.Multiline)))
                found.Add(app.Id);
        }

        return found;
    }

    public static async Task<WingetResult> InstallAsync(string id, Action<string> onLine, CancellationToken cancellation)
    {
        var result = await ProcessRunner.RunStreamingAsync("winget.exe", new[]
        {
            "install", "--id", id, "--exact", "--source", "winget", "--silent",
            "--accept-package-agreements", "--accept-source-agreements", "--disable-interactivity",
        }, onLine, cancellation, Utf8).ConfigureAwait(false);

        var already = result.ExitCode is AlreadyInstalled or NoApplicableUpgrade;
        return new WingetResult(result.ExitCode == 0 || already, already, result.ExitCode, result.StdOut);
    }

    public static async Task<WingetResult> UpgradeAllAsync(Action<string> onLine, CancellationToken cancellation)
    {
        var result = await ProcessRunner.RunStreamingAsync("winget.exe", new[]
        {
            "upgrade", "--all", "--silent", "--accept-package-agreements", "--accept-source-agreements", "--disable-interactivity",
        }, onLine, cancellation, Utf8).ConfigureAwait(false);

        var none = result.ExitCode == NoApplicableUpgrade;
        return new WingetResult(result.ExitCode == 0 || none, none, result.ExitCode, result.StdOut);
    }

    /// <summary>Cuántos programas tienen una versión nueva (cuenta las filas de la tabla de «winget upgrade»).</summary>
    public static (int Count, string Table) CountUpgrades()
    {
        var result = ProcessRunner.Run("winget.exe", new[] { "upgrade", "--accept-source-agreements", "--disable-interactivity" }, 120000, Utf8);
        var lines = result.StdOut.Split('\n').Select(l => l.TrimEnd('\r')).ToList();

        var separator = lines.FindIndex(l => l.Length > 10 && l.All(c => c == '-'));
        if (separator < 0)
            return (0, result.StdOut.Trim());

        var rows = new List<string>();
        for (var i = separator + 1; i < lines.Count; i++)
        {
            var line = lines[i];
            if (string.IsNullOrWhiteSpace(line))
                break;

            rows.Add(line);
        }

        // La última línea de la tabla es el resumen («3 actualizaciones disponibles»), no un programa.
        if (rows.Count > 0 && Regex.IsMatch(rows[^1], @"^\d+\s+\D+$") && rows[^1].Length < 60)
            rows.RemoveAt(rows.Count - 1);

        return (rows.Count, string.Join(Environment.NewLine, lines.Skip(Math.Max(0, separator - 1)).Take(rows.Count + 2)));
    }
}
