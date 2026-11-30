using System.IO;
using System.Text;
using WinForge.Core.Common;

namespace WinForge.Core.Repair;

public enum RepairGroup
{
    Integrity,
    Disk,
    Interface,
    Network,
    Updates,
    Devices,
}

/// <summary>Cuánto tarda, para que el usuario sepa qué esperar antes de pulsar.</summary>
public enum RepairDuration
{
    Instant,
    Minutes,
    Long,
}

/// <summary>Un paso de una reparación: una herramienta del sistema o un script de PowerShell.</summary>
/// <param name="LabelKey">Clave de texto corta que dice qué hace este paso (se muestra «Paso 2 de 4»).</param>
/// <param name="Optional">Si falla no se considera error (p. ej. liberar la IP cuando no hay ninguna).</param>
/// <param name="Utf16">sfc escribe en UTF-16 aunque se redirija la salida.</param>
public sealed record RepairStep(string LabelKey, string File, IReadOnlyList<string> Args, bool Optional = false, bool Utf16 = false)
{
    public static RepairStep Tool(string labelKey, string exeInSystem32, params string[] args) =>
        new(labelKey, ProcessRunner.System32(exeInSystem32), args);

    public static RepairStep Script(string labelKey, string script, bool optional = false)
    {
        // Mismo preludio que RunPowerShell: sin barras de progreso (ensucian la salida) y que un error corte el paso.
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes("$ProgressPreference='SilentlyContinue';$ErrorActionPreference='Stop';" + script));
        return new RepairStep(labelKey, ProcessRunner.System32(@"WindowsPowerShell\v1.0\powershell.exe"),
            new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-OutputFormat", "Text", "-EncodedCommand", encoded }, optional);
    }
}

/// <summary>
/// Una reparación de un clic. <see cref="Steps"/> se evalúa al ejecutar (algunas necesitan una ruta o una fecha del momento).
/// </summary>
public sealed class RepairAction
{
    public RepairAction(string id, RepairGroup group, RepairDuration duration, Func<IReadOnlyList<RepairStep>> steps,
        bool requiresReboot = false, bool confirm = false)
    {
        Id = id;
        Group = group;
        Duration = duration;
        Steps = steps;
        RequiresReboot = requiresReboot;
        Confirm = confirm;
    }

    public string Id { get; }
    public RepairGroup Group { get; }
    public RepairDuration Duration { get; }
    public Func<IReadOnlyList<RepairStep>> Steps { get; }
    public bool RequiresReboot { get; }

    /// <summary>Cambia algo que el usuario puede notar (cortes de red, trabajos de impresión, reglas): se pregunta antes.</summary>
    public bool Confirm { get; }

    public string NameKey => $"Repair.{Id}.Name";
    public string DescriptionKey => $"Repair.{Id}.Desc";
    public string ConfirmKey => $"Repair.{Id}.Confirm";
}

public static class RepairCatalog
{
    private static readonly string SystemDrive = Environment.GetEnvironmentVariable("SystemDrive") ?? "C:";

    /// <summary>Carpeta donde se guardan las copias que hace una reparación antes de cambiar nada (p. ej. las reglas del firewall).</summary>
    public static string BackupFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VGC Optimizer", "backups");

    /// <summary>Último respaldo de reglas de firewall hecho por «Restablecer firewall», para poder volver atrás.</summary>
    public static string FirewallBackupPath => Path.Combine(BackupFolder, "firewall-before-reset.wfw");

    /// <summary>Pregunta la hora a time.windows.com (NTP) y falla si el reloj del equipo se desvía más de 5 s. No depende del idioma de Windows.</summary>
    private const string NtpCheckScript =
        "$u = New-Object Net.Sockets.UdpClient; $u.Client.ReceiveTimeout = 5000; $u.Connect('time.windows.com', 123); " +
        "$b = New-Object byte[] 48; $b[0] = 0x1B; [void]$u.Send($b, 48); $ep = $null; $r = $u.Receive([ref]$ep); $u.Close(); " +
        "$secs = [BitConverter]::ToUInt32(@($r[43], $r[42], $r[41], $r[40]), 0); $frac = [BitConverter]::ToUInt32(@($r[47], $r[46], $r[45], $r[44]), 0); " +
        "$epoch = [datetime]::SpecifyKind([datetime]'1900-01-01', [DateTimeKind]::Utc); " +
        "$off = ($epoch.AddSeconds($secs + $frac / 4294967296.0) - [datetime]::UtcNow).TotalSeconds; " +
        "Write-Output ('time.windows.com: ' + [math]::Round($off, 2).ToString([Globalization.CultureInfo]::InvariantCulture) + ' s'); " +
        "if ([math]::Abs($off) -gt 5) { throw 'The clock is still more than 5 seconds off.' }";

    public static IReadOnlyList<RepairAction> All { get; } = new RepairAction[]
    {
        // ------------------------------------------------------------- Archivos de Windows
        new("Sfc", RepairGroup.Integrity, RepairDuration.Long,
            () => new[] { new RepairStep("Repair.Step.Scan", ProcessRunner.System32("sfc.exe"), new[] { "/scannow" }, Utf16: true) }),

        new("DismCheck", RepairGroup.Integrity, RepairDuration.Minutes,
            () => new[] { RepairStep.Tool("Repair.Step.Scan", "dism.exe", "/Online", "/Cleanup-Image", "/ScanHealth") }),

        new("DismRestore", RepairGroup.Integrity, RepairDuration.Long,
            () => new[] { RepairStep.Tool("Repair.Step.Repair", "dism.exe", "/Online", "/Cleanup-Image", "/RestoreHealth") }),

        new("ComponentCleanup", RepairGroup.Integrity, RepairDuration.Long,
            () => new[] { RepairStep.Tool("Repair.Step.Clean", "dism.exe", "/Online", "/Cleanup-Image", "/StartComponentCleanup") },
            confirm: true),

        new("WmiRepair", RepairGroup.Integrity, RepairDuration.Instant,
            () => new[]
            {
                RepairStep.Tool("Repair.Step.Verify", "wbem\\winmgmt.exe", "/verifyrepository"),
                RepairStep.Tool("Repair.Step.Repair", "wbem\\winmgmt.exe", "/salvagerepository"),
            }),

        new("PerfCounters", RepairGroup.Integrity, RepairDuration.Instant,
            () => new[] { RepairStep.Tool("Repair.Step.Rebuild", "lodctr.exe", "/R") }),

        // ------------------------------------------------------------------------- Disco
        new("Chkdsk", RepairGroup.Disk, RepairDuration.Long,
            () => new[] { RepairStep.Tool("Repair.Step.Scan", "chkdsk.exe", SystemDrive, "/scan") }),

        new("DiskOptimize", RepairGroup.Disk, RepairDuration.Minutes,
            () => new[] { RepairStep.Tool("Repair.Step.Optimize", "defrag.exe", SystemDrive, "/O", "/U") }),

        // --------------------------------------------------------- Interfaz y búsqueda
        new("RestartExplorer", RepairGroup.Interface, RepairDuration.Instant,
            () => new[]
            {
                RepairStep.Script("Repair.Step.Restart",
                    "Get-Process explorer -ErrorAction SilentlyContinue | Stop-Process -Force; Start-Sleep -Seconds 2; " +
                    "if (-not (Get-Process explorer -ErrorAction SilentlyContinue)) { Start-Process explorer.exe }"),
            }),

        new("IconCache", RepairGroup.Interface, RepairDuration.Instant,
            () => new[]
            {
                RepairStep.Script("Repair.Step.Rebuild",
                    "Get-Process explorer -ErrorAction SilentlyContinue | Stop-Process -Force; Start-Sleep -Seconds 1; " +
                    "$dir = Join-Path $env:LOCALAPPDATA 'Microsoft\\Windows\\Explorer'; " +
                    "Remove-Item (Join-Path $env:LOCALAPPDATA 'IconCache.db') -Force -ErrorAction SilentlyContinue; " +
                    "Get-ChildItem $dir -Filter 'iconcache_*.db' -Force -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue; " +
                    "Get-ChildItem $dir -Filter 'thumbcache_*.db' -Force -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue; " +
                    "Start-Process explorer.exe"),
            }),

        new("FontCache", RepairGroup.Interface, RepairDuration.Instant,
            () => new[]
            {
                RepairStep.Script("Repair.Step.Rebuild",
                    "Stop-Service FontCache -Force -ErrorAction SilentlyContinue; Stop-Service FontCache3.0.0.0 -Force -ErrorAction SilentlyContinue; " +
                    "Get-ChildItem \"$env:WINDIR\\ServiceProfiles\\LocalService\\AppData\\Local\\FontCache\" -Force -ErrorAction SilentlyContinue | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue; " +
                    "Remove-Item \"$env:WINDIR\\System32\\FNTCACHE.DAT\" -Force -ErrorAction SilentlyContinue; " +
                    "Start-Service FontCache -ErrorAction SilentlyContinue"),
            }),

        new("SearchRebuild", RepairGroup.Interface, RepairDuration.Minutes,
            () => new[]
            {
                RepairStep.Script("Repair.Step.Rebuild",
                    "Stop-Service WSearch -Force; " +
                    "Set-ItemProperty 'HKLM:\\SOFTWARE\\Microsoft\\Windows Search' -Name SetupCompletedSuccessfully -Value 0 -Type DWord; " +
                    "Start-Service WSearch"),
            },
            confirm: true),

        // --------------------------------------------------------------------------- Red
        new("FlushDns", RepairGroup.Network, RepairDuration.Instant,
            () => new[] { RepairStep.Tool("Repair.Step.Flush", "ipconfig.exe", "/flushdns") }),

        new("AdapterRestart", RepairGroup.Network, RepairDuration.Instant,
            () => new[]
            {
                RepairStep.Script("Repair.Step.Restart",
                    "$up = Get-NetAdapter -Physical | Where-Object Status -eq 'Up'; if (-not $up) { throw 'No active network adapter.' }; " +
                    "$up | Restart-NetAdapter -Confirm:$false; Write-Output ($up.Name -join ', ')"),
            },
            confirm: true),

        new("RenewIp", RepairGroup.Network, RepairDuration.Instant,
            () => new[]
            {
                new RepairStep("Repair.Step.Release", ProcessRunner.System32("ipconfig.exe"), new[] { "/release" }, Optional: true),
                RepairStep.Tool("Repair.Step.Renew", "ipconfig.exe", "/renew"),
            },
            confirm: true),

        new("ProxyReset", RepairGroup.Network, RepairDuration.Instant,
            () => new[] { RepairStep.Tool("Repair.Step.Reset", "netsh.exe", "winhttp", "reset", "proxy") }),

        new("Winsock", RepairGroup.Network, RepairDuration.Instant,
            () => new[] { RepairStep.Tool("Repair.Step.Reset", "netsh.exe", "winsock", "reset") },
            requiresReboot: true, confirm: true),

        new("IpReset", RepairGroup.Network, RepairDuration.Instant,
            () => new[] { RepairStep.Tool("Repair.Step.Reset", "netsh.exe", "int", "ip", "reset") },
            requiresReboot: true, confirm: true),

        new("NetFull", RepairGroup.Network, RepairDuration.Instant,
            () => new[]
            {
                RepairStep.Tool("Repair.Step.Flush", "ipconfig.exe", "/flushdns"),
                RepairStep.Tool("Repair.Step.ArpCache", "netsh.exe", "interface", "ip", "delete", "arpcache"),
                RepairStep.Tool("Repair.Step.Proxy", "netsh.exe", "winhttp", "reset", "proxy"),
                RepairStep.Tool("Repair.Step.Winsock", "netsh.exe", "winsock", "reset"),
                RepairStep.Tool("Repair.Step.IpStack", "netsh.exe", "int", "ip", "reset"),
                new RepairStep("Repair.Step.Release", ProcessRunner.System32("ipconfig.exe"), new[] { "/release" }, Optional: true),
                new RepairStep("Repair.Step.Renew", ProcessRunner.System32("ipconfig.exe"), new[] { "/renew" }, Optional: true),
            },
            requiresReboot: true, confirm: true),

        new("FirewallReset", RepairGroup.Network, RepairDuration.Instant,
            () =>
            {
                Directory.CreateDirectory(BackupFolder);
                return new[]
                {
                    RepairStep.Tool("Repair.Step.Backup", "netsh.exe", "advfirewall", "export", FirewallBackupPath),
                    RepairStep.Tool("Repair.Step.Reset", "netsh.exe", "advfirewall", "reset"),
                };
            },
            confirm: true),

        // -------------------------------------------------------- Actualizaciones y Store
        new("WuReset", RepairGroup.Updates, RepairDuration.Minutes,
            () => new[]
            {
                RepairStep.Script("Repair.Step.StopServices",
                    "foreach ($s in 'wuauserv','bits','cryptsvc','msiserver') { Stop-Service $s -Force -ErrorAction SilentlyContinue }"),
                RepairStep.Script("Repair.Step.RenameCaches",
                    "$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'; " +
                    "foreach ($p in \"$env:WINDIR\\SoftwareDistribution\", \"$env:WINDIR\\System32\\catroot2\") { " +
                    "if (Test-Path $p) { Rename-Item $p ((Split-Path $p -Leaf) + \".vgc-$stamp.bak\") -ErrorAction Stop } }"),
                RepairStep.Script("Repair.Step.StartServices",
                    "foreach ($s in 'cryptsvc','bits','wuauserv') { Set-Service $s -StartupType Manual -ErrorAction SilentlyContinue; Start-Service $s -ErrorAction SilentlyContinue }; " +
                    "Set-Service cryptsvc -StartupType Automatic -ErrorAction SilentlyContinue"),
            },
            requiresReboot: true, confirm: true),

        new("TimeSync", RepairGroup.Updates, RepairDuration.Instant,
            () => new[]
            {
                RepairStep.Script("Repair.Step.StartServices",
                    "Set-Service w32time -StartupType Automatic -ErrorAction SilentlyContinue; Start-Service w32time -ErrorAction SilentlyContinue; Start-Sleep -Seconds 3"),
                // Windows a veces contesta «no había información de hora» con código 0: el paso siguiente comprueba el resultado de verdad.
                new RepairStep("Repair.Step.Sync", ProcessRunner.System32("w32tm.exe"), new[] { "/resync", "/force" }, Optional: true),
                RepairStep.Script("Repair.Step.Verify", NtpCheckScript),
            }),

        new("StoreReset", RepairGroup.Updates, RepairDuration.Instant,
            () => new[] { RepairStep.Tool("Repair.Step.Reset", "wsreset.exe") }),

        new("StoreReregister", RepairGroup.Updates, RepairDuration.Minutes,
            () => new[]
            {
                RepairStep.Script("Repair.Step.Repair",
                    "$pkgs = Get-AppxPackage -AllUsers Microsoft.WindowsStore, Microsoft.StorePurchaseApp, Microsoft.DesktopAppInstaller; " +
                    "if (-not $pkgs) { throw 'Store packages not found.' }; " +
                    "foreach ($p in $pkgs) { Add-AppxPackage -DisableDevelopmentMode -Register (Join-Path $p.InstallLocation 'AppXManifest.xml'); Write-Output $p.Name }"),
            }),

        // ------------------------------------------------------------ Sonido e impresión
        new("AudioRestart", RepairGroup.Devices, RepairDuration.Instant,
            () => new[]
            {
                RepairStep.Script("Repair.Step.Restart", "Restart-Service Audiosrv -Force; Write-Output 'Audiosrv'"),
            }),

        new("BluetoothRestart", RepairGroup.Devices, RepairDuration.Instant,
            () => new[]
            {
                RepairStep.Script("Repair.Step.Restart",
                    "if (-not (Get-Service bthserv -ErrorAction SilentlyContinue)) { throw 'No Bluetooth service on this PC.' }; Restart-Service bthserv -Force; Write-Output 'bthserv'"),
            }),

        new("SpoolerClear", RepairGroup.Devices, RepairDuration.Instant,
            () => new[]
            {
                RepairStep.Script("Repair.Step.Restart",
                    "Stop-Service Spooler -Force; " +
                    "Get-ChildItem \"$env:WINDIR\\System32\\spool\\PRINTERS\" -Force -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue; " +
                    "Start-Service Spooler"),
            },
            confirm: true),
    };
}
