using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using WinForge.Core.Common;

namespace WinForge.Core.Drivers;

/// <summary>La tarjeta gráfica del equipo y su driver instalado.</summary>
/// <param name="Vendor">AMD, NVIDIA, Intel u otro.</param>
/// <param name="DriverVersion">Versión del driver tal como la informa Windows (p. ej. 32.0.21045.1000).</param>
public sealed record GpuInfo(string Name, string Vendor, string DriverVersion, DateTime? DriverDate, bool IsNotebook);

/// <summary>El procesador del equipo.</summary>
public sealed record CpuInfo(string Name, string Vendor);

/// <summary>La última versión que publica el fabricante de la gráfica.</summary>
/// <param name="Label">Nombre legible: «Adrenalin 26.8.1» / «GeForce Game Ready 617.42».</param>
/// <param name="Version">Versión que usa el fabricante (26.8.1 / 617.42).</param>
public sealed record VendorRelease(string Vendor, string Label, string Version, DateTime? Date, string Url, long? SizeBytes);

/// <summary>Resultado de comparar el driver instalado con el último del fabricante.</summary>
public enum VendorState { Unknown, UpToDate, NewerAvailable }

/// <summary>
/// Drivers de la gráfica y el procesador directamente desde el fabricante: averigua cuál es el último publicado (AMD y NVIDIA tienen páginas
/// públicas), descarga su instalador OFICIAL, comprueba su firma digital y lo abre para instalarlo. Nunca instala nada sin firma válida del fabricante.
/// </summary>
public static class VendorDrivers
{
    private const string BrowserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0 Safari/537.36";

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = true }) { Timeout = TimeSpan.FromMinutes(20) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(BrowserAgent);
        return client;
    }

    // ------------------------------------------------------------------ el equipo

    public static List<GpuInfo> ReadGpus()
    {
        const string script = """
            $items = @(Get-CimInstance Win32_VideoController -ErrorAction Stop | Where-Object { $_.PNPDeviceID -like 'PCI*' } | ForEach-Object {
                [pscustomobject]@{
                    Name = [string]$_.Name
                    Maker = [string]$_.AdapterCompatibility
                    Version = [string]$_.DriverVersion
                    Date = if ($_.DriverDate) { ([datetime]$_.DriverDate).ToString('yyyy-MM-dd') } else { '' }
                }
            })
            if ($items.Count -eq 0) { '[]' } else { ConvertTo-Json -InputObject $items -Compress }
            """;

        var gpus = new List<GpuInfo>();
        using var document = JsonDocument.Parse(RunPs(script));
        foreach (var item in document.RootElement.EnumerateArray())
        {
            var name = Text(item, "Name");
            var maker = Text(item, "Maker");
            var vendor = VendorOf($"{maker} {name}");
            DateTime? date = DateTime.TryParseExact(Text(item, "Date"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ? parsed : null;
            gpus.Add(new GpuInfo(name, vendor, Text(item, "Version"), date, name.Contains("Laptop", StringComparison.OrdinalIgnoreCase) || name.Contains("Mobile", StringComparison.OrdinalIgnoreCase)));
        }

        return gpus;
    }

    public static CpuInfo? ReadCpu()
    {
        const string script = "$c = Get-CimInstance Win32_Processor | Select-Object -First 1; ConvertTo-Json -InputObject ([pscustomobject]@{ Name = [string]$c.Name; Maker = [string]$c.Manufacturer }) -Compress";
        using var document = JsonDocument.Parse(RunPs(script));
        var name = Regex.Replace(Text(document.RootElement, "Name"), @"\s+", " ").Trim();
        return name.Length == 0 ? null : new CpuInfo(name, VendorOf($"{Text(document.RootElement, "Maker")} {name}"));
    }

    public static string VendorOf(string text)
    {
        if (text.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)) return "NVIDIA";
        if (text.Contains("AMD", StringComparison.OrdinalIgnoreCase) || text.Contains("Advanced Micro", StringComparison.OrdinalIgnoreCase) || text.Contains("Radeon", StringComparison.OrdinalIgnoreCase)) return "AMD";
        if (text.Contains("Intel", StringComparison.OrdinalIgnoreCase)) return "Intel";
        return "Other";
    }

    // ------------------------------------------------------------------ última versión del fabricante

    /// <summary>La última versión que publica el fabricante para esta gráfica (null si no se puede averiguar: otro fabricante o sin conexión).</summary>
    public static async Task<VendorRelease?> LatestAsync(GpuInfo gpu, CancellationToken ct) => gpu.Vendor switch
    {
        "AMD" => await LatestAmdAsync(ct),
        "NVIDIA" => await LatestNvidiaAsync(gpu, ct),
        _ => null,
    };

    /// <summary>
    /// AMD: la página «última versión» redirige a su centro de descargas, que incluye el enlace del instalador de Adrenalin más reciente
    /// (con la versión y la fecha en el nombre del archivo).
    /// </summary>
    private static async Task<VendorRelease?> LatestAmdAsync(CancellationToken ct)
    {
        var html = await Http.GetStringAsync("https://www.amd.com/en/support/kb/release-notes/rn-rad-win-latest", ct);
        var match = Regex.Match(html, @"https://drivers\.amd\.com/drivers/installer/[\d\.]+/whql/amd-software-adrenalin-edition-(?<version>[\d\.]+)-minimalsetup-(?<date>\d{6})_web\.exe", RegexOptions.IgnoreCase);
        if (!match.Success)
            return null;

        DateTime? date = DateTime.TryParseExact(match.Groups["date"].Value, "yyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ? parsed : null;
        var url = match.Value;
        return new VendorRelease("AMD", $"Adrenalin {match.Groups["version"].Value}", match.Groups["version"].Value, date, url, await SizeAsync(url, "https://www.amd.com/", ct));
    }

    /// <summary>NVIDIA: consulta pública de su web de descargas (el instalador «Game Ready» es el mismo para toda la serie).</summary>
    private static async Task<VendorRelease?> LatestNvidiaAsync(GpuInfo gpu, CancellationToken ct)
    {
        // El número de la serie (RTX 40, GTX 16…) sale del nombre de la tarjeta; se busca su identificador en la lista oficial.
        var token = Regex.Match(gpu.Name, @"\b(?<kind>RTX|GTX)\s*(?<num>\d{2})\d{2}\b", RegexOptions.IgnoreCase);
        if (!token.Success)
            return null;

        var seriesXml = XDocument.Parse(await Http.GetStringAsync("https://www.nvidia.com/Download/API/lookupValueSearch.aspx?TypeID=2&ParentID=1", ct));
        var wanted = $"{token.Groups["kind"].Value.ToUpperInvariant()} {token.Groups["num"].Value} Series";
        var series = seriesXml.Descendants("LookupValue")
            .Select(v => (Id: v.Element("Value")?.Value ?? string.Empty, Name: v.Element("Name")?.Value ?? string.Empty))
            .FirstOrDefault(s => s.Name.Contains(wanted, StringComparison.OrdinalIgnoreCase) && s.Name.Contains("Notebooks", StringComparison.OrdinalIgnoreCase) == gpu.IsNotebook);

        if (series.Id.Length == 0)
            return null;

        var lookup = $"https://gfwsl.geforce.com/services_toolkit/services/com/nvidia/services/AjaxDriverService.php?func=DriverManualLookup&psid={series.Id}&pfid=&osID=135&languageCode=1033&beta=0&isWHQL=0&dltype=-1&dch=1&upCRD=0&qnf=0&sort1=0&numberOfResults=1";
        using var json = JsonDocument.Parse(await Http.GetStringAsync(lookup, ct));
        if (!json.RootElement.TryGetProperty("IDS", out var ids) || ids.ValueKind != JsonValueKind.Array || ids.GetArrayLength() == 0)
            return null;

        var info = ids[0].GetProperty("downloadInfo");
        var version = Text(info, "Version");
        var url = Text(info, "DownloadURL");
        if (version.Length == 0 || !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return null;

        DateTime? date = DateTime.TryParse(Text(info, "ReleaseDateTime"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ? parsed : null;
        return new VendorRelease("NVIDIA", $"GeForce Game Ready {version}", version, date, url, await SizeAsync(url, null, ct));
    }

    private static async Task<long?> SizeAsync(string url, string? referer, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Head, url);
            if (referer is not null)
                request.Headers.Referrer = new Uri(referer);

            using var response = await Http.SendAsync(request, ct);
            return response.IsSuccessStatusCode ? response.Content.Headers.ContentLength : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return null;
        }
    }

    // ------------------------------------------------------------------ comparar

    /// <summary>
    /// NVIDIA: la versión sale del número de driver de Windows (32.0.15.6094 → 560.94) y se compara. AMD: Windows no usa el número de Adrenalin,
    /// así que se compara la fecha del driver instalado con la de la última versión (con una semana de margen).
    /// </summary>
    public static VendorState Compare(GpuInfo gpu, VendorRelease latest)
    {
        if (gpu.Vendor == "NVIDIA" && NvidiaVersion(gpu.DriverVersion) is { } installed && decimal.TryParse(latest.Version, NumberStyles.Number, CultureInfo.InvariantCulture, out var newest))
            return newest > installed ? VendorState.NewerAvailable : VendorState.UpToDate;

        if (gpu.DriverDate is { } have && latest.Date is { } released)
            return released > have.AddDays(7) ? VendorState.NewerAvailable : VendorState.UpToDate;

        return VendorState.Unknown;
    }

    /// <summary>«32.0.15.6094» → 560.94 (los dos últimos grupos, sus 5 últimos dígitos).</summary>
    public static decimal? NvidiaVersion(string windowsVersion)
    {
        var parts = windowsVersion.Split('.');
        if (parts.Length < 4)
            return null;

        var digits = (parts[2] + parts[3]).TrimStart('0');
        if (digits.Length < 5)
            return null;

        digits = digits[^5..];
        return decimal.TryParse($"{digits[..3]}.{digits[3..]}", NumberStyles.Number, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    // ------------------------------------------------------------------ descargar y comprobar

    /// <summary>
    /// Descarga el instalador oficial a una carpeta temporal y comprueba que tiene firma digital VÁLIDA del fabricante.
    /// Si la firma no es válida, borra el archivo y falla: nunca se abre algo que no esté firmado por el fabricante.
    /// </summary>
    public static async Task<string> DownloadAsync(VendorRelease release, IProgress<double> progress, CancellationToken ct)
    {
        var folder = Path.Combine(Path.GetTempPath(), "VGCOptimizer-drivers");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, Path.GetFileName(new Uri(release.Url).LocalPath));

        using var request = new HttpRequestMessage(HttpMethod.Get, release.Url);
        if (release.Vendor == "AMD")
            request.Headers.Referrer = new Uri("https://www.amd.com/");

        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        var total = response.Content.Headers.ContentLength ?? release.SizeBytes ?? 0;

        await using (var source = await response.Content.ReadAsStreamAsync(ct))
        await using (var target = File.Create(path))
        {
            var buffer = new byte[256 * 1024];
            long done = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, ct)) > 0)
            {
                await target.WriteAsync(buffer.AsMemory(0, read), ct);
                done += read;
                if (total > 0)
                    progress.Report(done * 100.0 / total);
            }
        }

        if (!HasValidSignature(path, release.Vendor, out var problem))
        {
            try { File.Delete(path); } catch (IOException) { /* queda en temporal */ }
            throw new InvalidOperationException(problem);
        }

        return path;
    }

    /// <summary>true si el archivo tiene firma Authenticode válida y el firmante es el fabricante.</summary>
    public static bool HasValidSignature(string path, string vendor, out string problem)
    {
        var script = $"$s = Get-AuthenticodeSignature -LiteralPath '{path.Replace("'", "''")}'; ConvertTo-Json -InputObject ([pscustomobject]@{{ Status = [string]$s.Status; Subject = [string]$s.SignerCertificate.Subject }}) -Compress";
        using var document = JsonDocument.Parse(RunPs(script));
        var status = Text(document.RootElement, "Status");
        var subject = Text(document.RootElement, "Subject");
        var expected = vendor switch { "AMD" => "Advanced Micro Devices", "NVIDIA" => "NVIDIA", "Intel" => "Intel", _ => vendor };

        if (status != "Valid")
        {
            problem = $"The downloaded installer has no valid digital signature ({status}).";
            return false;
        }

        if (!subject.Contains(expected, StringComparison.OrdinalIgnoreCase))
        {
            problem = $"The installer is signed by someone else ({subject}).";
            return false;
        }

        problem = string.Empty;
        return true;
    }

    /// <summary>Abre el instalador (pide permisos de Administrador por sí mismo). El instalador del fabricante hace el resto.</summary>
    public static void Launch(string installerPath) =>
        Process.Start(new ProcessStartInfo(installerPath) { UseShellExecute = true });

    // ------------------------------------------------------------------ páginas oficiales

    /// <summary>Página oficial del controlador de chipset del procesador (es lo que actualiza el «driver del procesador»).</summary>
    public static string? CpuChipsetPage(string vendor) => vendor switch
    {
        "AMD" => "https://www.amd.com/en/support/download/drivers.html",
        "Intel" => "https://www.intel.com/content/www/us/en/download/19347/intel-chipset-device-software.html",
        _ => null,
    };

    public static string? GpuPage(string vendor) => vendor switch
    {
        "AMD" => "https://www.amd.com/en/support/download/drivers.html",
        "NVIDIA" => "https://www.nvidia.com/Download/index.aspx",
        "Intel" => "https://www.intel.com/content/www/us/en/download-center/home.html",
        _ => null,
    };

    // ------------------------------------------------------------------ utilidades

    private static string RunPs(string script)
    {
        var result = ProcessRunner.RunPowerShell(script, 120000);
        if (!result.Success)
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(result.Output) ? "PowerShell error" : result.Output);

        return result.StdOut.Trim();
    }

    private static string Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value.ToString() : string.Empty;
}
