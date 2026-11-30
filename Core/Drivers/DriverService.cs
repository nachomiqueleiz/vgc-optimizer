using System.Globalization;
using System.Text.Json;
using WinForge.Core.Common;

namespace WinForge.Core.Drivers;

/// <summary>Un driver instalado, tal y como lo informa Windows.</summary>
public sealed record InstalledDriver(string DeviceName, string Manufacturer, string Version, DateTime? Date, string DeviceClass, string InfName, bool IsSigned)
{
    /// <summary>Años que tiene el driver (null si Windows no informa la fecha).</summary>
    public double? AgeYears => Date is null ? null : (DateTime.Now - Date.Value).TotalDays / 365.25;

    /// <summary>
    /// Los drivers que vienen con Windows (de Microsoft o genéricos como «Standard SATA AHCI») los actualiza Windows Update: su fecha (a veces de 2006)
    /// no significa que estén viejos. Los de fabricantes se instalan como «oemNN.inf»; los que no, vienen con el propio sistema.
    /// </summary>
    public bool IsBuiltIn => Manufacturer.Contains("Microsoft", StringComparison.OrdinalIgnoreCase)
                             || !InfName.StartsWith("oem", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Un dispositivo del árbol USB (controladora, hub o dispositivo conectado) con su driver.</summary>
public sealed record DeviceNode(string InstanceId, string Name, string DeviceClass, string Manufacturer, string Service, string Version, DateTime? Date,
    string InfName, int ProblemCode, string ParentId, IReadOnlyList<string> HardwareIds)
{
    public int Depth { get; init; }

    public bool IsController => InstanceId.StartsWith("PCI\\", StringComparison.OrdinalIgnoreCase);

    public bool IsHub => !IsController && (Service.StartsWith("usbhub", StringComparison.OrdinalIgnoreCase)
                                           || InstanceId.Contains("ROOT_HUB", StringComparison.OrdinalIgnoreCase));

    public bool IsBluetooth => DeviceClass.Equals("Bluetooth", StringComparison.OrdinalIgnoreCase);

    /// <summary>Driver que viene con Windows (Microsoft o un .inf que no es «oemNN»).</summary>
    public bool IsBuiltIn => Manufacturer.Contains("Microsoft", StringComparison.OrdinalIgnoreCase)
                             || (InfName.Length > 0 && !InfName.StartsWith("oem", StringComparison.OrdinalIgnoreCase));
}

/// <summary>Un dispositivo que Windows marca con error (sin driver, driver roto…).</summary>
public sealed record ProblemDevice(string Name, string DeviceClass, int ErrorCode);

/// <summary>Un driver que Windows Update ofrece y todavía no está instalado.</summary>
public sealed record AvailableDriver(string Id, int Revision, string Title, string Manufacturer, string Model, string DeviceClass, DateTime? Date, double SizeMb, string Description, string HardwareId = "");

/// <summary>Resultado de instalar un driver.</summary>
public sealed record DriverInstallResult(string Title, bool Success, int ResultCode, bool RebootRequired);

/// <summary>Resumen de una instalación: qué se instaló y si hace falta reiniciar.</summary>
public sealed record DriverInstallReport(IReadOnlyList<DriverInstallResult> Results, bool RebootRequired)
{
    public int Succeeded => Results.Count(r => r.Success);
    public int Failed => Results.Count(r => !r.Success);
}

/// <summary>
/// Drivers: lista los instalados, detecta dispositivos con problemas y busca/instala drivers nuevos a través de Windows Update
/// (la fuente oficial de Microsoft: drivers firmados y certificados por Microsoft, la misma que usa «Configuración → Windows Update → Opciones avanzadas»).
/// </summary>
public static class DriverService
{
    /// <summary>true si una directiva del equipo impide que Windows Update ofrezca drivers (algunas "optimizaciones" la activan).</summary>
    public static bool WindowsUpdateDriversBlocked()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate");
            return key?.GetValue("ExcludeWUDriversInQualityUpdate") is int value && value == 1;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // ------------------------------------------------------------------ instalados

    public static List<InstalledDriver> ReadInstalled()
    {
        const string script = """
            $items = @(Get-CimInstance Win32_PnPSignedDriver -ErrorAction Stop | Where-Object { $_.DeviceName } | ForEach-Object {
                [pscustomobject]@{
                    Name = [string]$_.DeviceName
                    Maker = [string]$_.Manufacturer
                    Version = [string]$_.DriverVersion
                    Date = if ($_.DriverDate) { ([datetime]$_.DriverDate).ToString('yyyy-MM-dd') } else { '' }
                    Class = [string]$_.DeviceClass
                    Inf = [string]$_.InfName
                    Signed = [bool]$_.IsSigned
                }
            })
            if ($items.Count -eq 0) { '[]' } else { ConvertTo-Json -InputObject $items -Compress }
            """;

        var list = new List<InstalledDriver>();
        using var document = JsonDocument.Parse(RunPs(script, 120000));
        foreach (var item in document.RootElement.EnumerateArray())
        {
            DateTime? date = DateTime.TryParseExact(Text(item, "Date"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ? parsed : null;
            list.Add(new InstalledDriver(Text(item, "Name"), Text(item, "Maker"), Text(item, "Version"), date, Text(item, "Class"), Text(item, "Inf"),
                item.TryGetProperty("Signed", out var signed) && signed.ValueKind == JsonValueKind.True));
        }

        return list;
    }

    public static List<ProblemDevice> ReadProblems()
    {
        const string script = """
            $items = @(Get-PnpDevice -PresentOnly -ErrorAction SilentlyContinue | Where-Object { $_.Status -eq 'Error' -or ($_.Problem -and $_.Problem -ne 'CM_PROB_NONE' -and $_.Problem -ne 0) } | ForEach-Object {
                [pscustomobject]@{ Name = [string]$(if ($_.FriendlyName) { $_.FriendlyName } else { $_.InstanceId }); Class = [string]$_.Class; Code = [int]$_.ConfigManagerErrorCode }
            })
            if ($items.Count -eq 0) { '[]' } else { ConvertTo-Json -InputObject $items -Compress }
            """;

        var list = new List<ProblemDevice>();
        using var document = JsonDocument.Parse(RunPs(script, 90000));
        foreach (var item in document.RootElement.EnumerateArray())
        {
            list.Add(new ProblemDevice(Text(item, "Name"), Text(item, "Class"), item.TryGetProperty("Code", out var code) && code.TryGetInt32(out var number) ? number : 0));
        }

        return list;
    }

    // ------------------------------------------------------------------ hubs, controladoras y dispositivos USB

    /// <summary>
    /// Le pide a Windows que vuelva a recorrer todo el hardware (controladoras y hubs incluidos) para detectar dispositivos nuevos o
    /// que no se enumeraron bien. Es lo mismo que «Buscar cambios de hardware» del Administrador de dispositivos. Necesita Administrador.
    /// </summary>
    public static ProcessResult RescanHardware() =>
        ProcessRunner.Run(ProcessRunner.System32("pnputil.exe"), new[] { "/scan-devices" }, 60000);

    /// <summary>Reinicia un dispositivo (lo desactiva y activa de nuevo). En un hub, vuelve a enumerar todo lo que cuelga de él.</summary>
    public static ProcessResult RestartDevice(string instanceId) =>
        ProcessRunner.Run(ProcessRunner.System32("pnputil.exe"), new[] { "/restart-device", instanceId }, 60000);

    /// <summary>
    /// Árbol de controladoras USB → hubs → dispositivos conectados (y los Bluetooth), con el driver de cada uno. Los datos son
    /// los reales del equipo (Win32_PnPEntity + Win32_PnPSignedDriver + la propiedad «padre» de cada dispositivo).
    /// </summary>
    public static List<DeviceNode> ReadDeviceTree()
    {
        const string script = """
            $ent = @(Get-CimInstance Win32_PnPEntity -ErrorAction Stop | Where-Object { $_.DeviceID })
            $drv = @{}
            Get-CimInstance Win32_PnPSignedDriver -ErrorAction SilentlyContinue | ForEach-Object { if ($_.DeviceID) { $drv[[string]$_.DeviceID] = $_ } }
            $items = @(foreach ($e in $ent) {
                $d = $drv[[string]$e.DeviceID]
                [pscustomobject]@{
                    Id = [string]$e.DeviceID
                    Name = [string]$e.Name
                    Class = [string]$e.PNPClass
                    Maker = [string]$e.Manufacturer
                    Service = [string]$e.Service
                    Ver = if ($d) { [string]$d.DriverVersion } else { '' }
                    Date = if ($d -and $d.DriverDate) { ([datetime]$d.DriverDate).ToString('yyyy-MM-dd') } else { '' }
                    Inf = if ($d) { [string]$d.InfName } else { '' }
                    Prob = [int]$e.ConfigManagerErrorCode
                    Hw = @(@($e.HardwareID) + @($e.CompatibleID) | Where-Object { $_ })
                }
            })
            if ($items.Count -eq 0) { '[]' } else { ConvertTo-Json -InputObject $items -Compress }
            """;

        var all = new List<DeviceNode>();
        using (var document = JsonDocument.Parse(RunPs(script, 180000)))
        {
            foreach (var item in document.RootElement.EnumerateArray())
            {
                DateTime? date = DateTime.TryParseExact(Text(item, "Date"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ? parsed : null;
                var hardware = new List<string>();
                if (item.TryGetProperty("Hw", out var hw))
                {
                    if (hw.ValueKind == JsonValueKind.Array)
                        hardware.AddRange(hw.EnumerateArray().Select(h => h.ToString()));
                    else if (hw.ValueKind == JsonValueKind.String)
                        hardware.Add(hw.GetString() ?? string.Empty);
                }

                all.Add(new DeviceNode(Text(item, "Id"), Text(item, "Name"), Text(item, "Class"), Text(item, "Maker"), Text(item, "Service"),
                    Text(item, "Ver"), date, Text(item, "Inf"), item.TryGetProperty("Prob", out var p) && p.TryGetInt32(out var code) ? code : 0,
                    ParentOf(Text(item, "Id")), hardware));
            }
        }

        return BuildUsbTree(all);
    }

    /// <summary>Instancia del dispositivo «padre» (el hub o la controladora de la que cuelga), leída con la API de configuración de Windows.</summary>
    private static string ParentOf(string instanceId)
    {
        try
        {
            if (CM_Locate_DevNodeW(out var node, instanceId, 0) != 0 || CM_Get_Parent(out var parent, node, 0) != 0)
                return string.Empty;

            var buffer = new System.Text.StringBuilder(512);
            return CM_Get_Device_IDW(parent, buffer, buffer.Capacity, 0) == 0 ? buffer.ToString() : string.Empty;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return string.Empty;
        }
    }

    [System.Runtime.InteropServices.DllImport("cfgmgr32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int CM_Locate_DevNodeW(out uint devInst, string deviceId, uint flags);

    [System.Runtime.InteropServices.DllImport("cfgmgr32.dll")]
    private static extern int CM_Get_Parent(out uint parentDevInst, uint devInst, uint flags);

    [System.Runtime.InteropServices.DllImport("cfgmgr32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int CM_Get_Device_IDW(uint devInst, System.Text.StringBuilder buffer, int length, uint flags);

    // Clases que cuelgan de un puerto USB y se muestran (las HID, el audio y los volúmenes son «hojas» sin interés: ya las representa su dispositivo USB).
    private static readonly HashSet<string> ShownBelowUsb = new(StringComparer.OrdinalIgnoreCase)
    {
        "USB", "USBDevice", "Bluetooth", "Camera", "Image", "DiskDrive", "Net", "MEDIA", "XboxComposite", "SmartCardReader", "Biometric", "Printer", "Ports", "WPD",
    };

    private static List<DeviceNode> BuildUsbTree(List<DeviceNode> all)
    {
        var byId = all.GroupBy(n => n.InstanceId, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        bool IsUsbChain(DeviceNode node)
        {
            for (var current = node; ; )
            {
                if (current.InstanceId.StartsWith("USB\\", StringComparison.OrdinalIgnoreCase) || current.InstanceId.StartsWith("USBSTOR\\", StringComparison.OrdinalIgnoreCase))
                    return true;
                if (!byId.TryGetValue(current.ParentId, out var parent) || ReferenceEquals(parent, current))
                    return false;
                current = parent;
            }
        }

        bool IsShown(DeviceNode node)
        {
            // Las controladoras (xHCI/EHCI) son dispositivos PCI de clase USB.
            if (node.DeviceClass.Equals("USB", StringComparison.OrdinalIgnoreCase) && node.InstanceId.StartsWith("PCI\\", StringComparison.OrdinalIgnoreCase))
                return true;

            // Las interfaces de un dispositivo compuesto («&MI_00») ya salen dentro de su dispositivo.
            if (node.InstanceId.Contains("&MI_", StringComparison.OrdinalIgnoreCase))
                return false;

            // Cada dispositivo físico es un nodo «USB\VID_xxxx&PID_xxxx» sea cual sea su clase (un ratón es HIDClass, un pendrive DiskDrive…).
            if (node.InstanceId.StartsWith("USB\\", StringComparison.OrdinalIgnoreCase))
                return true;

            return ShownBelowUsb.Contains(node.DeviceClass) && IsUsbChain(node);
        }

        var shown = all.Where(IsShown).ToList();
        var shownIds = new HashSet<string>(shown.Select(n => n.InstanceId), StringComparer.OrdinalIgnoreCase);

        // Profundidad = número de antepasados mostrados; el padre mostrado más cercano decide el orden de la rama.
        string NearestShownParent(DeviceNode node)
        {
            var guard = 0;
            var parentId = node.ParentId;
            while (parentId.Length > 0 && guard++ < 32)
            {
                if (shownIds.Contains(parentId))
                    return parentId;
                if (!byId.TryGetValue(parentId, out var parent))
                    return string.Empty;
                parentId = parent.ParentId;
            }

            return string.Empty;
        }

        var children = shown.ToLookup(NearestShownParent, StringComparer.OrdinalIgnoreCase);
        var result = new List<DeviceNode>();

        void Walk(string parentId, int depth)
        {
            foreach (var node in children[parentId].OrderBy(n => n.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                result.Add(node with { Depth = depth });
                Walk(node.InstanceId, depth + 1);
            }
        }

        Walk(string.Empty, 0);
        return result;
    }

    // ------------------------------------------------------------------ Windows Update

    /// <summary>Busca en Windows Update drivers que se pueden instalar. Tarda de 20 a 90 segundos (consulta a los servidores de Microsoft).</summary>
    public static List<AvailableDriver> SearchUpdates()
    {
        const string script = """
            $session = New-Object -ComObject Microsoft.Update.Session
            $searcher = $session.CreateUpdateSearcher()
            $result = $searcher.Search("IsInstalled=0 and Type='Driver' and IsHidden=0")
            $items = @(foreach ($u in $result.Updates) {
                [pscustomobject]@{
                    Id = [string]$u.Identity.UpdateID
                    Rev = [int]$u.Identity.RevisionNumber
                    Title = [string]$u.Title
                    Maker = [string]$u.DriverManufacturer
                    Model = [string]$u.DriverModel
                    Class = [string]$u.DriverClass
                    Date = if ($u.DriverVerDate) { ([datetime]$u.DriverVerDate).ToString('yyyy-MM-dd') } else { '' }
                    Size = [math]::Round(([double]$u.MaxDownloadSize) / 1MB, 1)
                    Desc = [string]$u.Description
                    Hw = [string]$u.DriverHardwareID
                }
            })
            if ($items.Count -eq 0) { '[]' } else { ConvertTo-Json -InputObject $items -Compress }
            """;

        var list = new List<AvailableDriver>();
        using var document = JsonDocument.Parse(RunPs(script, 240000));
        foreach (var item in document.RootElement.EnumerateArray())
        {
            DateTime? date = DateTime.TryParseExact(Text(item, "Date"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ? parsed : null;
            var size = item.TryGetProperty("Size", out var s) && s.TryGetDouble(out var megabytes) ? megabytes : 0;
            var revision = item.TryGetProperty("Rev", out var r) && r.TryGetInt32(out var rev) ? rev : 0;
            list.Add(new AvailableDriver(Text(item, "Id"), revision, Text(item, "Title"), Text(item, "Maker"), Text(item, "Model"), Text(item, "Class"), date, size, Text(item, "Desc"), Text(item, "Hw")));
        }

        return list.OrderBy(d => d.DeviceClass, StringComparer.OrdinalIgnoreCase).ThenBy(d => d.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>Descarga e instala los drivers elegidos desde Windows Update. Necesita permisos de Administrador y puede tardar varios minutos.</summary>
    public static DriverInstallReport Install(IReadOnlyList<AvailableDriver> drivers)
    {
        if (drivers.Count == 0)
            return new DriverInstallReport(Array.Empty<DriverInstallResult>(), false);

        var ids = string.Join(",", drivers.Select(d => "'" + d.Id.Replace("'", "''") + "'"));
        var script = $$"""
            $wanted = @({{ids}})
            $session = New-Object -ComObject Microsoft.Update.Session
            $searcher = $session.CreateUpdateSearcher()
            $found = $searcher.Search("IsInstalled=0 and Type='Driver' and IsHidden=0")
            $collection = New-Object -ComObject Microsoft.Update.UpdateColl
            foreach ($u in $found.Updates) { if ($wanted -contains [string]$u.Identity.UpdateID) { if (-not $u.EulaAccepted) { $u.AcceptEula() }; [void]$collection.Add($u) } }
            if ($collection.Count -eq 0) { throw 'None of the selected drivers is offered by Windows Update any more.' }

            $downloader = $session.CreateUpdateDownloader()
            $downloader.Updates = $collection
            $download = $downloader.Download()
            if ($download.ResultCode -ne 2 -and $download.ResultCode -ne 3) { throw "Download failed (code $($download.ResultCode))." }

            $installer = $session.CreateUpdateInstaller()
            $installer.Updates = $collection
            $install = $installer.Install()

            $rows = @(for ($i = 0; $i -lt $collection.Count; $i++) {
                $r = $install.GetUpdateResult($i)
                [pscustomobject]@{ Title = [string]$collection.Item($i).Title; Code = [int]$r.ResultCode; Reboot = [bool]$r.RebootRequired }
            })
            ConvertTo-Json -InputObject ([pscustomobject]@{ Reboot = [bool]$install.RebootRequired; Items = $rows }) -Compress -Depth 4
            """;

        using var document = JsonDocument.Parse(RunPs(script, 1800000));
        var results = new List<DriverInstallResult>();
        if (document.RootElement.TryGetProperty("Items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                var code = item.TryGetProperty("Code", out var c) && c.TryGetInt32(out var number) ? number : 0;
                var reboot = item.TryGetProperty("Reboot", out var rb) && rb.ValueKind == JsonValueKind.True;

                // 2 = instalado, 3 = instalado con errores menores (el driver ya funciona).
                results.Add(new DriverInstallResult(Text(item, "Title"), code is 2 or 3, code, reboot));
            }
        }

        var rebootRequired = document.RootElement.TryGetProperty("Reboot", out var any) && any.ValueKind == JsonValueKind.True;
        return new DriverInstallReport(results, rebootRequired || results.Any(r => r.RebootRequired));
    }

    // ------------------------------------------------------------------ webs de los fabricantes

    /// <summary>Página oficial para descargar drivers según el fabricante (o null si no se conoce una buena).</summary>
    public static string? VendorPage(string manufacturer, string deviceName)
    {
        var text = $"{manufacturer} {deviceName}";
        bool Has(string word) => text.Contains(word, StringComparison.OrdinalIgnoreCase);

        if (Has("NVIDIA")) return "https://www.nvidia.com/Download/index.aspx";
        if (Has("AMD") || Has("Advanced Micro Devices") || Has("Radeon")) return "https://www.amd.com/en/support/download/drivers.html";
        if (Has("Intel")) return "https://www.intel.com/content/www/us/en/download-center/home.html";
        if (Has("Realtek")) return "https://www.realtek.com/Download";
        if (Has("Qualcomm") || Has("Atheros")) return "https://www.qualcomm.com/support";
        if (Has("MediaTek")) return "https://www.mediatek.com/support";
        if (Has("Killer")) return "https://www.intel.com/content/www/us/en/support/products/118274/wireless/killer-wireless.html";
        if (Has("ASUS")) return "https://www.asus.com/support/download-center/";
        if (Has("GIGABYTE")) return "https://www.gigabyte.com/Support";
        if (Has("MSI") || Has("Micro-Star")) return "https://www.msi.com/support/download";
        if (Has("ASRock")) return "https://www.asrock.com/support/index.asp";
        if (Has("Logitech")) return "https://support.logi.com/hc/en-us/articles/360024693213";
        if (Has("Razer")) return "https://www.razer.com/synapse-3";
        if (Has("Creative")) return "https://support.creative.com/";
        if (Has("Samsung")) return "https://semiconductor.samsung.com/consumer-storage/support/tools/";
        if (Has("Western Digital") || Has("WD")) return "https://support-en.wd.com/app/products/downloads";
        return null;
    }

    // ------------------------------------------------------------------ utilidades

    /// <summary>Grupo legible de una clase de dispositivo de Windows (DISPLAY → Gráfica, NET → Red…).</summary>
    public static string Group(string deviceClass) => deviceClass.ToUpperInvariant() switch
    {
        "DISPLAY" => "Display",
        "NET" => "Net",
        "MEDIA" => "Audio",
        "HDC" or "SCSIADAPTER" or "DISKDRIVE" or "STORAGEVOLUME" => "Storage",
        "BLUETOOTH" => "Bluetooth",
        "PROCESSOR" => "Processor",
        "SYSTEM" or "FIRMWARE" => "System",
        "USB" or "HIDCLASS" or "MOUSE" or "KEYBOARD" => "Input",
        _ => "Other",
    };

    private static string RunPs(string script, int timeoutMs)
    {
        var result = ProcessRunner.RunPowerShell(script, timeoutMs);
        if (!result.Success)
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(result.Output) ? "PowerShell error" : result.Output);

        return result.StdOut.Trim();
    }

    private static string Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value.ToString() : string.Empty;
}
