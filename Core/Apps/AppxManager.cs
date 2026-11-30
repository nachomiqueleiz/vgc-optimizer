using System.Text.Json;
using WinForge.Core.Common;

namespace WinForge.Core.Apps;

/// <summary>Una aplicación instalada de la Microsoft Store (paquete Appx) que se puede desinstalar.</summary>
public sealed record AppxApp(string Name, string FullName, string Publisher, string Version, bool Recommended, string Display);

/// <summary>Lista y desinstala aplicaciones de Microsoft Store. Nunca muestra componentes del sistema ni paquetes no desinstalables.</summary>
public static class AppxManager
{
    // Aplicaciones preinstaladas o promocionales que casi nadie usa. No incluye nada necesario para Windows.
    private static readonly Dictionary<string, string> KnownBloat = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Microsoft.BingNews"] = "Microsoft News (Bing News)",
        ["Microsoft.BingWeather"] = "Weather (Bing Weather)",
        ["Microsoft.BingFinance"] = "Money (Bing Finance)",
        ["Microsoft.BingSports"] = "Sports (Bing Sports)",
        ["Microsoft.BingSearch"] = "Bing Search",
        ["Microsoft.GetHelp"] = "Get Help",
        ["Microsoft.Getstarted"] = "Tips",
        ["Microsoft.Microsoft3DViewer"] = "3D Viewer",
        ["Microsoft.MicrosoftOfficeHub"] = "Microsoft 365 (Office Hub)",
        ["Microsoft.MicrosoftSolitaireCollection"] = "Microsoft Solitaire Collection",
        ["Microsoft.MixedReality.Portal"] = "Mixed Reality Portal",
        ["Microsoft.People"] = "People",
        ["Microsoft.Print3D"] = "Print 3D",
        ["Microsoft.SkypeApp"] = "Skype",
        ["Microsoft.WindowsFeedbackHub"] = "Feedback Hub",
        ["Microsoft.WindowsMaps"] = "Maps",
        ["Microsoft.YourPhone"] = "Phone Link",
        ["Microsoft.ZuneVideo"] = "Movies and TV",
        ["Microsoft.549981C3F5F10"] = "Cortana",
        ["Microsoft.PowerAutomateDesktop"] = "Power Automate",
        ["Microsoft.Windows.DevHome"] = "Dev Home",
        ["Microsoft.OutlookForWindows"] = "Outlook (new)",
        ["Microsoft.OneConnect"] = "Mobile Plans",
        ["Microsoft.Wallet"] = "Microsoft Pay",
        ["MicrosoftTeams"] = "Microsoft Teams (personal)",
        ["MSTeams"] = "Microsoft Teams",
        ["Clipchamp.Clipchamp"] = "Clipchamp",
        ["SpotifyAB.SpotifyMusic"] = "Spotify (preinstalled)",
        ["Disney.37853FC22B2CE"] = "Disney+",
        ["4DF9E0F8.Netflix"] = "Netflix",
        ["AmazonVideo.PrimeVideo"] = "Prime Video",
        ["BytedancePte.Ltd.TikTok"] = "TikTok",
        ["Facebook.Facebook"] = "Facebook",
        ["Facebook.InstagramBeta"] = "Instagram",
    };

    // Nunca se listan: sin ellos Windows o la propia Tienda dejan de funcionar.
    private static readonly string[] Essential =
    {
        "Microsoft.WindowsStore", "Microsoft.StorePurchaseApp", "Microsoft.DesktopAppInstaller", "Microsoft.SecHealthUI",
        "Microsoft.Windows.ShellExperienceHost", "Microsoft.Windows.StartMenuExperienceHost", "Microsoft.AAD.BrokerPlugin",
        "Microsoft.Windows.Search", "Microsoft.LockApp", "Microsoft.Windows.CloudExperienceHost", "Microsoft.AccountsControl",
        "Microsoft.VCLibs", "Microsoft.UI.Xaml", "Microsoft.NET", "Microsoft.WindowsAppRuntime", "Microsoft.Windows.Apprep",
        "windows.immersivecontrolpanel", "MicrosoftWindows.Client", "Microsoft.XboxIdentityProvider", "Microsoft.GamingServices",
    };

    private const string ListScript = """
        $items = @(Get-AppxPackage | Where-Object { -not $_.IsFramework -and -not $_.NonRemovable -and -not $_.IsResourcePackage -and $_.SignatureKind -ne 'System' } |
            ForEach-Object { [pscustomobject]@{ Name = [string]$_.Name; FullName = [string]$_.PackageFullName; Publisher = [string]$_.Publisher; Version = [string]$_.Version } })
        if ($items.Count -eq 0) { '[]' } else { ConvertTo-Json -InputObject $items -Compress }
        """;

    public static List<AppxApp> Load()
    {
        var result = ProcessRunner.RunPowerShell(ListScript, timeoutMs: 120000);
        if (!result.Success)
            throw new InvalidOperationException(result.Output);

        var apps = new List<AppxApp>();
        using var document = JsonDocument.Parse(result.StdOut.Trim());
        foreach (var item in document.RootElement.EnumerateArray())
        {
            var name = item.GetProperty("Name").GetString() ?? string.Empty;
            if (name.Length == 0 || Essential.Any(e => name.StartsWith(e, StringComparison.OrdinalIgnoreCase)))
                continue;

            var promo = name.Contains("CandyCrush", StringComparison.OrdinalIgnoreCase);
            var known = KnownBloat.TryGetValue(name, out var display);

            apps.Add(new AppxApp(
                name,
                item.GetProperty("FullName").GetString() ?? string.Empty,
                CleanPublisher(item.GetProperty("Publisher").GetString()),
                item.GetProperty("Version").GetString() ?? string.Empty,
                known || promo,
                known ? display! : name));
        }

        return apps.OrderByDescending(a => a.Recommended).ThenBy(a => a.Display, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>Desinstala el paquete para el usuario actual. Se puede reinstalar desde Microsoft Store.</summary>
    public static void Remove(AppxApp app)
    {
        var full = app.FullName.Replace("'", "''");
        var result = ProcessRunner.RunPowerShell($"Remove-AppxPackage -Package '{full}' -ErrorAction Stop", timeoutMs: 180000);
        if (!result.Success)
            throw new InvalidOperationException(result.Output);
    }

    // CN=Microsoft Corporation, O=..., → "Microsoft Corporation"
    private static string CleanPublisher(string? publisher)
    {
        if (string.IsNullOrEmpty(publisher))
            return string.Empty;

        var cn = publisher.Split(',').Select(p => p.Trim()).FirstOrDefault(p => p.StartsWith("CN=", StringComparison.OrdinalIgnoreCase));
        return cn is null ? publisher : cn[3..].Trim('"');
    }
}
