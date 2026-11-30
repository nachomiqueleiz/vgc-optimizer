using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;
using WinForge.Core.Common;
using WinForge.Core.Drivers;
using WinForge.Core.Platform;
using WinForge.Core.Startup;
using WinForge.Core.Tweaks;

namespace WinForge.Core.Check;

public enum CheckState
{
    Good,
    Warning,
    Info,
    Unknown,
}

public enum FixKind
{
    None,

    /// <summary>Se resuelve aplicando un tweak de la lista (se puede revertir desde Tweaks).</summary>
    Tweak,

    /// <summary>Se resuelve en otra sección de la app.</summary>
    Navigate,

    /// <summary>Se resuelve con una acción propia de este chequeo (con «deshacer»).</summary>
    Action,
}

/// <summary>El resultado de un chequeo: su estado y qué frase mostrar (clave «Check.&lt;Id&gt;.&lt;Suffix&gt;») con sus argumentos.</summary>
public sealed record CheckResult(CheckState State, string Suffix, params object[] Args);

public sealed class CheckSpec
{
    public CheckSpec(string id, string glyph, Func<CheckResult> run, FixKind fix = FixKind.None, string? target = null,
        Func<string?>? fixAction = null, Func<string?>? undoAction = null)
    {
        Id = id;
        Glyph = glyph;
        Run = run;
        Fix = fix;
        Target = target;
        FixAction = fixAction;
        UndoAction = undoAction;
    }

    public string Id { get; }
    public string Glyph { get; }
    public Func<CheckResult> Run { get; }
    public FixKind Fix { get; }

    /// <summary>Id del tweak (FixKind.Tweak) o clave de la sección (FixKind.Navigate).</summary>
    public string? Target { get; }

    public Func<string?>? FixAction { get; }
    public Func<string?>? UndoAction { get; }

    public string NameKey => $"Check.{Id}.Name";
    public string FixKey => $"Check.{Id}.Fix";
}

/// <summary>
/// «Chequeo de configuración»: mira de verdad cómo está el equipo (monitor, RAM, plan de energía, drivers, disco, inicio…) y dice
/// qué conviene cambiar para jugar mejor, con el arreglo al lado cuando se puede hacer desde la app.
/// </summary>
public static class ConfigCheck
{
    private static readonly Lazy<IReadOnlyList<TweakBase>> Tweaks = new(TweakCatalog.Create);

    // Refresco anterior, para poder deshacer el cambio.
    private static int _previousHz;

    public static IReadOnlyList<CheckSpec> All { get; } = new[]
    {
        new CheckSpec("Refresh", "\uE7F4", Refresh, FixKind.Action,
            fixAction: () =>
            {
                var info = DisplayModes.Read();
                if (info is null)
                    return "EnumDisplaySettings failed.";

                _previousHz = info.CurrentHz;
                return DisplayModes.SetRefresh(info.MaxHz);
            },
            undoAction: () => _previousHz > 0 ? DisplayModes.SetRefresh(_previousHz) : null),

        new CheckSpec("Ram", "\uE964", RamSpeed),
        new CheckSpec("RamChannel", "\uE964", RamChannel),
        new CheckSpec("MonitorCable", "\uE7F4", MonitorCable),
        new CheckSpec("Power", "\uE945", PowerPlan, FixKind.Navigate, "Power"),
        TweakCheck("GameMode", "\uE7FC", "GameMode"),
        TweakCheck("GameDvr", "\uE714", "GameDvrOff"),
        TweakCheck("MouseAccel", "\uE962", "MouseAccelOff"),
        new CheckSpec("Vbs", "\uE72E", Vbs, FixKind.Navigate, "Tweaks"),
        new CheckSpec("GpuDriver", "\uE772", GpuDriver, FixKind.Navigate, "Drivers"),
        new CheckSpec("Disk", "\uEDA2", DiskSpace, FixKind.Navigate, "Cleaner"),
        new CheckSpec("DiskType", "\uEDA2", DiskType),
        new CheckSpec("Startup", "\uE7E8", StartupApps, FixKind.Navigate, "Startup"),
        new CheckSpec("Connection", "\uE839", Connection),
        new CheckSpec("Reboot", "\uE777", PendingReboot),
    };

    private static CheckSpec TweakCheck(string id, string glyph, string tweakId) =>
        new(id, glyph, () =>
        {
            var tweak = Tweaks.Value.FirstOrDefault(t => t.Id == tweakId);
            if (tweak is null)
                return new CheckResult(CheckState.Unknown, "Unknown");

            try
            {
                return tweak.IsActive() ? new CheckResult(CheckState.Good, "Good") : new CheckResult(CheckState.Warning, "Bad");
            }
            catch (Exception)
            {
                return new CheckResult(CheckState.Unknown, "Unknown");
            }
        }, FixKind.Tweak, tweakId);

    // ------------------------------------------------------------------ comprobaciones

    private static CheckResult Refresh()
    {
        var info = DisplayModes.Read();
        if (info is null)
            return new CheckResult(CheckState.Unknown, "Unknown");

        return info.CurrentHz >= info.MaxHz - 1
            ? new CheckResult(CheckState.Good, "Good", info.CurrentHz, $"{info.Width}×{info.Height}")
            : new CheckResult(CheckState.Warning, "Bad", info.CurrentHz, info.MaxHz, $"{info.Width}×{info.Height}");
    }

    private sealed record Module(int Speed, int Configured, double Gb);

    private static CheckResult RamSpeed()
    {
        const string script = """
            $m = @(Get-CimInstance Win32_PhysicalMemory | ForEach-Object { [pscustomobject]@{ Speed = [int]$_.Speed; Cfg = [int]$_.ConfiguredClockSpeed; Cap = [double]$_.Capacity } })
            if ($m.Count -eq 0) { '[]' } else { ConvertTo-Json -InputObject $m -Compress }
            """;

        var result = ProcessRunner.RunPowerShell(script, 60000);
        if (!result.Success)
            return new CheckResult(CheckState.Unknown, "Unknown");

        var modules = new List<Module>();
        using (var document = JsonDocument.Parse(result.StdOut.Trim()))
        {
            foreach (var item in document.RootElement.EnumerateArray())
            {
                modules.Add(new Module(Int(item, "Speed"), Int(item, "Cfg"), Math.Round(Dbl(item, "Cap") / 1073741824.0, 1)));
            }
        }

        var known = modules.Where(m => m.Speed > 0 && m.Configured > 0).ToList();
        if (known.Count == 0)
            return new CheckResult(CheckState.Unknown, "Unknown");

        var configured = known.Min(m => m.Configured);
        var rated = known.Max(m => m.Speed);

        // El SMBIOS informa la velocidad que admite el módulo (el perfil XMP/EXPO) y la que realmente usa: si la usada es bastante menor, falta activarlo en la BIOS.
        return configured >= rated * 0.92
            ? new CheckResult(CheckState.Good, "Good", configured, Math.Round(modules.Sum(m => m.Gb)))
            : new CheckResult(CheckState.Warning, "Bad", configured, rated);
    }

    /// <summary>
    /// ¿La RAM trabaja en doble canal? Con un solo módulo (o dos en el mismo canal) la memoria da la mitad de ancho de banda: en juegos y en
    /// gráficas integradas se nota mucho. El canal se deduce de la etiqueta de la ranura («DIMM_A2», «ChannelB-DIMM0»…).
    /// </summary>
    private static CheckResult RamChannel()
    {
        const string script = """
            $m = @(Get-CimInstance Win32_PhysicalMemory | ForEach-Object { [pscustomobject]@{ Slot = [string]$_.DeviceLocator; Bank = [string]$_.BankLabel } })
            if ($m.Count -eq 0) { '[]' } else { ConvertTo-Json -InputObject $m -Compress }
            """;

        var result = ProcessRunner.RunPowerShell(script, 60000);
        if (!result.Success)
            return new CheckResult(CheckState.Unknown, "Unknown");

        var slots = new List<(string Slot, string Bank)>();
        using (var document = JsonDocument.Parse(result.StdOut.Trim()))
        {
            foreach (var item in document.RootElement.EnumerateArray())
            {
                slots.Add((item.TryGetProperty("Slot", out var s) ? s.GetString() ?? string.Empty : string.Empty,
                    item.TryGetProperty("Bank", out var b) ? b.GetString() ?? string.Empty : string.Empty));
            }
        }

        if (slots.Count == 0)
            return new CheckResult(CheckState.Unknown, "Unknown");

        // Letra de canal (A, B, C, D) de cada módulo, si la etiqueta la trae.
        static string Channel(string slot, string bank)
        {
            var match = System.Text.RegularExpressions.Regex.Match(slot + " " + bank, @"(?:CHANNEL|CHAN|CH|DIMM)[_\- ]?([A-D])", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            return match.Success ? match.Groups[1].Value.ToUpperInvariant() : string.Empty;
        }

        var channels = slots.Select(s => Channel(s.Slot, s.Bank)).Where(c => c.Length > 0).Distinct().ToList();
        var single = slots.Count == 1 || (channels.Count == 1 && slots.Count > 1);

        if (!single)
            return new CheckResult(CheckState.Good, "Good", slots.Count);

        // Muchos portátiles llevan la RAM soldada en doble canal aunque se vea un solo módulo: ahí solo se avisa.
        return SystemMetrics.IsLaptop
            ? new CheckResult(CheckState.Info, "Laptop", slots.Count)
            : new CheckResult(CheckState.Warning, "Bad", slots.Count);
    }

    /// <summary>
    /// ¿El monitor está enchufado a la tarjeta gráfica o a la placa madre? Si el PC tiene gráfica dedicada y el escritorio lo dibuja la
    /// integrada del procesador, todo se ve con la parte lenta: es el fallo más común y se arregla cambiando el cable de puerto.
    /// </summary>
    private static CheckResult MonitorCable()
    {
        var adapter = DisplayModes.PrimaryAdapterName();
        if (string.IsNullOrWhiteSpace(adapter))
            return new CheckResult(CheckState.Unknown, "Unknown");

        var controllers = new List<string>();
        var result = ProcessRunner.RunPowerShell("(Get-CimInstance Win32_VideoController | ForEach-Object { $_.Name }) -join \"`n\"", 60000);
        if (result.Success)
            controllers.AddRange(result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

        static bool Integrated(string name) =>
            System.Text.RegularExpressions.Regex.IsMatch(name, @"Intel\(R\).*(UHD|HD|Iris|Graphics Family)|Radeon\(TM\) (Vega )?Graphics|Radeon Graphics$|Vega \d+ Graphics|Basic Display",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        var dedicated = controllers.Where(c => !Integrated(c) && !c.Contains("Basic", StringComparison.OrdinalIgnoreCase)).ToList();
        if (Integrated(adapter) && dedicated.Count > 0)
        {
            return SystemMetrics.IsLaptop
                ? new CheckResult(CheckState.Info, "Laptop", adapter, dedicated[0])
                : new CheckResult(CheckState.Warning, "Bad", adapter, dedicated[0]);
        }

        return new CheckResult(CheckState.Good, "Good", adapter);
    }

    private static CheckResult PowerPlan()
    {
        var plans = PowerPlans.List();
        var active = plans.FirstOrDefault(p => p.IsActive);
        if (active is null)
            return new CheckResult(CheckState.Unknown, "Unknown");

        var name = active.Name;
        var performance = active.Guid is PowerPlans.UltimateGuid or PowerPlans.HighPerformanceGuid
                          || name.Contains("VGC MAX", StringComparison.OrdinalIgnoreCase)
                          || PowerPlans.IsOwn(active.Line);
        if (performance)
            return new CheckResult(CheckState.Good, "Good", name);

        // En un portátil el plan equilibrado es lo normal: se avisa pero sin alarmar.
        return SystemMetrics.IsLaptop
            ? new CheckResult(CheckState.Info, "Laptop", name)
            : new CheckResult(CheckState.Warning, "Bad", name);
    }

    private static CheckResult Vbs()
    {
        const string script = """
            $g = Get-CimInstance -Namespace root\Microsoft\Windows\DeviceGuard -ClassName Win32_DeviceGuard -ErrorAction Stop
            ConvertTo-Json -InputObject ([pscustomobject]@{ Vbs = [int]$g.VirtualizationBasedSecurityStatus; Services = @($g.SecurityServicesRunning) }) -Compress
            """;

        var result = ProcessRunner.RunPowerShell(script, 60000);
        if (!result.Success)
            return new CheckResult(CheckState.Unknown, "Unknown");

        using var document = JsonDocument.Parse(result.StdOut.Trim());
        var vbs = Int(document.RootElement, "Vbs");
        return vbs == 2
            ? new CheckResult(CheckState.Info, "On")
            : new CheckResult(CheckState.Good, "Good");
    }

    private static CheckResult GpuDriver()
    {
        var gpus = VendorDrivers.ReadGpus().Where(g => g.DriverDate is not null).ToList();
        if (gpus.Count == 0)
            return new CheckResult(CheckState.Unknown, "Unknown");

        // Se mira la gráfica dedicada (la de driver más reciente entre las de fabricante), no la integrada de Microsoft.
        var gpu = gpus.OrderByDescending(g => g.DriverDate).First();
        var months = (int)((DateTime.Now - gpu.DriverDate!.Value).TotalDays / 30.4);
        return months >= 12
            ? new CheckResult(CheckState.Warning, "Bad", gpu.Name, months)
            : new CheckResult(CheckState.Good, "Good", gpu.Name, months);
    }

    private static CheckResult DiskSpace()
    {
        var root = Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";
        var drive = new DriveInfo(root);
        var freePercent = (int)Math.Round(100.0 * drive.AvailableFreeSpace / drive.TotalSize);
        var freeGb = Math.Round(drive.AvailableFreeSpace / 1073741824.0);
        return freePercent < 12
            ? new CheckResult(CheckState.Warning, "Bad", root.TrimEnd('\\'), freeGb, freePercent)
            : new CheckResult(CheckState.Good, "Good", root.TrimEnd('\\'), freeGb, freePercent);
    }

    private static CheckResult DiskType()
    {
        const string script = """
            $letter = $env:SystemDrive.TrimEnd(':')
            $number = (Get-Partition -DriveLetter $letter -ErrorAction Stop).DiskNumber
            $d = Get-PhysicalDisk -ErrorAction Stop | Where-Object { [string]$_.DeviceId -eq [string]$number } | Select-Object -First 1
            ConvertTo-Json -InputObject ([pscustomobject]@{ Media = [string]$d.MediaType; Bus = [string]$d.BusType }) -Compress
            """;

        var result = ProcessRunner.RunPowerShell(script, 60000);
        if (!result.Success)
            return new CheckResult(CheckState.Unknown, "Unknown");

        using var document = JsonDocument.Parse(result.StdOut.Trim());
        var media = document.RootElement.TryGetProperty("Media", out var m) ? m.GetString() ?? string.Empty : string.Empty;
        var bus = document.RootElement.TryGetProperty("Bus", out var b) ? b.GetString() ?? string.Empty : string.Empty;

        if (media.Equals("HDD", StringComparison.OrdinalIgnoreCase))
            return new CheckResult(CheckState.Warning, "Hdd");

        if (media.Equals("SSD", StringComparison.OrdinalIgnoreCase))
            return new CheckResult(CheckState.Good, "Good", bus.Equals("NVMe", StringComparison.OrdinalIgnoreCase) ? "NVMe" : "SSD");

        return new CheckResult(CheckState.Unknown, "Unknown");
    }

    private static CheckResult StartupApps()
    {
        var enabled = StartupManager.Load().Count(e => e.Enabled);
        return enabled > 12
            ? new CheckResult(CheckState.Warning, "Bad", enabled)
            : new CheckResult(CheckState.Good, "Good", enabled);
    }

    private static CheckResult Connection()
    {
        var active = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up
                        && n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                        && n.GetIPProperties().GatewayAddresses.Any(g => g.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
                                                                         && !g.Address.Equals(System.Net.IPAddress.Any)))
            .FirstOrDefault();

        if (active is null)
            return new CheckResult(CheckState.Unknown, "None");

        return active.NetworkInterfaceType == NetworkInterfaceType.Wireless80211
            ? new CheckResult(CheckState.Info, "Wifi", active.Name)
            : new CheckResult(CheckState.Good, "Good", active.Name);
    }

    private static CheckResult PendingReboot()
    {
        static bool Exists(string path)
        {
            using var key = Registry.LocalMachine.OpenSubKey(path);
            return key is not null;
        }

        var pending = Exists(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending")
                      || Exists(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired");

        return pending ? new CheckResult(CheckState.Warning, "Bad") : new CheckResult(CheckState.Good, "Good");
    }

    private static int Int(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.TryGetInt32(out var number) ? number : 0;

    private static double Dbl(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.TryGetDouble(out var number) ? number : 0;
}
