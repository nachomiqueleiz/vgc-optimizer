using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using WinForge.Services;

namespace WinForge.Core.Update;

/// <summary>Una versión nueva disponible: dónde está el instalador, su suma SHA-256 y las notas de la versión.</summary>
public sealed record UpdateInfo(Version Version, string Tag, string DownloadUrl, string Sha256, long Size, string Notes, string PageUrl);

/// <summary>
/// Actualizaciones de la propia app. Busca la versión más reciente en una página de «Releases» de GitHub (o en un JSON propio),
/// descarga el instalador, comprueba su SHA-256 y lo ejecuta en silencio: el instalador cierra la app, se pone encima de la versión
/// anterior (sin tocar tu configuración) y la vuelve a abrir.
/// </summary>
public static class UpdateService
{
    /// <summary>
    /// De dónde salen las versiones. «usuario/repositorio» de GitHub (con el instalador subido como archivo de una Release; el repositorio tiene que ser
    /// público para que los equipos de tus amigos puedan consultarlo) o la dirección de un JSON {"version","url","sha256","notes"}.
    /// Vacío = las actualizaciones no están configuradas.
    /// </summary>
    public const string DefaultSource = "nachomiqueleiz/vgc-optimizer";

    private const string InstallerName = "VGCOptimizer-Setup.exe";

    public static string Source =>
        string.IsNullOrWhiteSpace(SettingsService.Current.General.UpdateSource) ? DefaultSource : SettingsService.Current.General.UpdateSource.Trim();

    public static bool IsConfigured => Source.Length > 0;

    public static Version CurrentVersion
    {
        get
        {
            var version = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0);
            return new Version(version.Major, version.Minor, Math.Max(0, version.Build));
        }
    }

    public static string CurrentVersionText => CurrentVersion.ToString(3);

    private static HttpClient NewClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("VGC-Optimizer/" + CurrentVersionText);
        return http;
    }

    /// <summary>La versión más reciente publicada, o null si no hay una más nueva que la instalada. Lanza si no se puede consultar.</summary>
    public static async Task<UpdateInfo?> CheckAsync(CancellationToken ct = default)
    {
        var source = Source;
        if (source.Length == 0)
            throw new InvalidOperationException("not-configured");

        using var http = NewClient();
        var info = source.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? await FromManifestAsync(http, source, ct)
            : await FromGitHubAsync(http, source, ct);

        return info is not null && info.Version > CurrentVersion ? info : null;
    }

    private static async Task<UpdateInfo?> FromGitHubAsync(HttpClient http, string repo, CancellationToken ct)
    {
        var json = await http.GetStringAsync($"https://api.github.com/repos/{repo}/releases/latest", ct);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var tag = root.GetProperty("tag_name").GetString() ?? string.Empty;
        if (!TryParseVersion(tag, out var version))
            return null;

        string? url = null, sha = null;
        long size = 0;
        foreach (var asset in root.GetProperty("assets").EnumerateArray())
        {
            var name = asset.GetProperty("name").GetString() ?? string.Empty;
            if (name.Equals(InstallerName, StringComparison.OrdinalIgnoreCase))
            {
                url = asset.GetProperty("browser_download_url").GetString();
                size = asset.GetProperty("size").GetInt64();
                var digest = asset.TryGetProperty("digest", out var d) ? d.GetString() ?? string.Empty : string.Empty;
                if (digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                    sha = digest[7..];
            }
        }

        // Si GitHub no calculó la suma, se acepta un archivo «VGCOptimizer-Setup.exe.sha256» subido a la misma Release.
        if (sha is null)
        {
            foreach (var asset in root.GetProperty("assets").EnumerateArray())
            {
                if ((asset.GetProperty("name").GetString() ?? string.Empty).Equals(InstallerName + ".sha256", StringComparison.OrdinalIgnoreCase))
                {
                    var text = await http.GetStringAsync(asset.GetProperty("browser_download_url").GetString(), ct);
                    var match = Regex.Match(text, "[0-9a-fA-F]{64}");
                    if (match.Success)
                        sha = match.Value;
                }
            }
        }

        if (url is null || sha is null)
            throw new InvalidOperationException("The release has no installer or no checksum.");

        return new UpdateInfo(version, tag, url, sha, size, root.TryGetProperty("body", out var body) ? body.GetString() ?? string.Empty : string.Empty,
            root.TryGetProperty("html_url", out var page) ? page.GetString() ?? string.Empty : string.Empty);
    }

    private static async Task<UpdateInfo?> FromManifestAsync(HttpClient http, string url, CancellationToken ct)
    {
        using var document = JsonDocument.Parse(await http.GetStringAsync(url, ct));
        var root = document.RootElement;
        var versionText = root.GetProperty("version").GetString() ?? string.Empty;
        if (!TryParseVersion(versionText, out var version))
            return null;

        return new UpdateInfo(version, versionText, root.GetProperty("url").GetString() ?? string.Empty, root.GetProperty("sha256").GetString() ?? string.Empty,
            root.TryGetProperty("size", out var size) && size.TryGetInt64(out var bytes) ? bytes : 0,
            root.TryGetProperty("notes", out var notes) ? notes.GetString() ?? string.Empty : string.Empty, string.Empty);
    }

    public static bool TryParseVersion(string text, out Version version)
    {
        var match = Regex.Match(text, @"\d+(\.\d+){1,3}");
        if (match.Success && Version.TryParse(match.Value, out var parsed))
        {
            version = new Version(parsed.Major, parsed.Minor, Math.Max(0, parsed.Build));
            return true;
        }

        version = new Version(0, 0, 0);
        return false;
    }

    /// <summary>Descarga el instalador y comprueba su SHA-256; si no coincide lo borra y lanza. Devuelve la ruta del instalador.</summary>
    public static async Task<string> DownloadAsync(UpdateInfo info, IProgress<double> progress, CancellationToken ct)
    {
        if (info.Sha256.Length != 64 || string.IsNullOrWhiteSpace(info.DownloadUrl))
            throw new InvalidOperationException("The update has no valid checksum.");

        var folder = Path.Combine(Path.GetTempPath(), "VGCOptimizer-update");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, $"VGCOptimizer-Setup-{info.Version}.exe");

        Exception? last = null;
        for (var attempt = 1; attempt <= 4; attempt++)
        {
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
                http.DefaultRequestHeaders.UserAgent.ParseAdd("VGC-Optimizer/" + CurrentVersionText);
                using var response = await http.GetAsync(info.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
                response.EnsureSuccessStatusCode();
                var total = response.Content.Headers.ContentLength ?? info.Size;

                await using (var source = await response.Content.ReadAsStreamAsync(ct))
                await using (var target = File.Create(path))
                {
                    var buffer = new byte[81920];
                    long done = 0;
                    int read;
                    while ((read = await source.ReadAsync(buffer, ct)) > 0)
                    {
                        await target.WriteAsync(buffer.AsMemory(0, read), ct);
                        done += read;
                        if (total > 0)
                            progress.Report(Math.Min(1, done / (double)total));
                    }
                }

                string hash;
                await using (var stream = File.OpenRead(path))
                    hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));

                if (!hash.Equals(info.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    File.Delete(path);
                    throw new InvalidDataException("checksum");
                }

                return path;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                last = ex;
                await Task.Delay(1500, ct);
            }
        }

        throw last ?? new IOException("download failed");
    }

    /// <summary>
    /// Lanza el instalador en silencio. Con «/RELAUNCH=1» el asistente vuelve a abrir la app al terminar; «/TASKS=""» evita que una
    /// actualización descargue componentes opcionales que no se pidieron. La app debe cerrarse justo después de llamar a esto.
    /// </summary>
    public static void LaunchInstaller(string installerPath)
    {
        Process.Start(new ProcessStartInfo(installerPath, "/SILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /TASKS=\"\" /RELAUNCH=1")
        {
            UseShellExecute = true,
            Verb = "runas",
        });
    }
}
