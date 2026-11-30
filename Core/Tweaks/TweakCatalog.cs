using Microsoft.Win32;
using WinForge.Core.Common;

namespace WinForge.Core.Tweaks;

/// <summary>Todas las optimizaciones disponibles. Cada una es reversible y consulta su estado real.</summary>
public static class TweakCatalog
{
    private const string SystemProfile = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile";
    private const string TcpInterfaces = @"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces";
    private const string ReserveManagerKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\ReserveManager";

    private static void SetReservedStorage(bool enabled)
    {
        var result = ProcessRunner.Run(ProcessRunner.System32("dism.exe"),
            new[] { "/Online", "/Set-ReservedStorageState", enabled ? "/State:Enabled" : "/State:Disabled" }, 180000);

        if (result.ExitCode == 740)
            throw new InvalidOperationException(WinForge.Localization.LocalizationManager.T("Tweaks.NeedsAdmin"));

        if (!result.Success)
            throw new InvalidOperationException($"DISM ({result.ExitCode}): {result.Output}");

        RegistryAccess.Write(RegistryHive.LocalMachine, ReserveManagerKey, "ShippedWithReserves", enabled ? 1 : 0, RegistryValueKind.DWord);
    }
    private const string NetworkClass = @"SYSTEM\CurrentControlSet\Control\Class\{4D36E972-E325-11CE-BFC1-08002BE10318}";
    private const string GameConfigStore = @"System\GameConfigStore";
    private const string GraphicsDrivers = @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers";
    private const string ExplorerAdvanced = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
    private const string ContentDelivery = @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager";
    private const string PolicySystem = @"SOFTWARE\Policies\Microsoft\Windows\System";
    private const string PolicyWindowsUpdate = @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate";

    public static IReadOnlyList<TweakBase> Create() => CreateCore().Concat(TweakCatalogExtra.Create()).ToList();

    private static List<TweakBase> CreateCore() => new List<TweakBase>
    {
        // ====================================================== Kernel / BCD
        new BcdTweak("DisableDynamicTick", TweakCategory.Kernel, Rating.Medium, Rating.Low, true,
            element: "disabledynamictick", tweakValue: "yes"),

        new BcdTweak("NoPlatformClock", TweakCategory.Kernel, Rating.Medium, Rating.Low, true,
            element: "useplatformclock", tweakValue: null),

        new HpetDeviceTweak("DisableHpetDevice", TweakCategory.Kernel, Rating.Low, Rating.Medium, true),

        new RegistryTweak("GlobalTimerResolution", TweakCategory.Kernel, Rating.Medium, Rating.Low, true,
            RegValue.Lm(@"SYSTEM\CurrentControlSet\Control\Session Manager\kernel", "GlobalTimerResolutionRequests", 1)),

        new RegistryTweak("PowerThrottlingOff", TweakCategory.Kernel, Rating.Medium, Rating.Low, false,
            RegValue.Lm(@"SYSTEM\CurrentControlSet\Control\Power\PowerThrottling", "PowerThrottlingOff", 1)),

        new RegistryTweak("ForegroundPriority", TweakCategory.Kernel, Rating.Low, Rating.Low, false,
            RegValue.Lm(@"SYSTEM\CurrentControlSet\Control\PriorityControl", "Win32PrioritySeparation", 0x26, stock: 2)),

        new RegistryTweak("KeepKernelInRam", TweakCategory.Kernel, Rating.Low, Rating.Medium, true,
            RegValue.Lm(@"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management", "DisablePagingExecutive", 1, stock: 0)),

        new RegistryTweak("MmcssResponsiveness", TweakCategory.Kernel, Rating.Low, Rating.Low, false,
            RegValue.Lm(SystemProfile, "SystemResponsiveness", 0, stock: 20)),

        new DelegateTweak("MemoryCompressionOff", TweakCategory.Kernel, Rating.Low, Rating.Medium, true,
            isActive: () => Shell.Ps("(Get-MMAgent).MemoryCompression").Equals("False", StringComparison.OrdinalIgnoreCase),
            apply: () => Shell.Ps("Disable-MMAgent -MemoryCompression"),
            revert: () => Shell.Ps("Enable-MMAgent -MemoryCompression")),

        new RegistryTweak("FastShutdown", TweakCategory.Kernel, Rating.Low, Rating.Low, false,
            RegValue.CuString(@"Control Panel\Desktop", "AutoEndTasks", "1", stock: "0"),
            RegValue.CuString(@"Control Panel\Desktop", "HungAppTimeout", "2000", stock: "5000"),
            RegValue.CuString(@"Control Panel\Desktop", "WaitToKillAppTimeout", "2000", stock: "20000"),
            RegValue.LmString(@"SYSTEM\CurrentControlSet\Control", "WaitToKillServiceTimeout", "2000", stock: "5000")),

        new RegistryTweak("HvciOff", TweakCategory.Kernel, Rating.High, Rating.High, true,
            RegValue.Lm(@"SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity", "Enabled", 0)),

        // ============================================================ Red
        new RegistryTweak("NagleOff", TweakCategory.Network, Rating.Medium, Rating.Low, true, TcpInterfaceValues),

        new RegistryTweak("NetworkThrottlingOff", TweakCategory.Network, Rating.Medium, Rating.Low, false,
            RegValue.Lm(SystemProfile, "NetworkThrottlingIndex", 0xFFFFFFFF, stock: 10)),

        new RegistryTweak("TcpPortsTimeWait", TweakCategory.Network, Rating.Low, Rating.Low, true,
            RegValue.Lm(@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters", "TcpTimedWaitDelay", 30),
            RegValue.Lm(@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters", "MaxUserPort", 65534)),

        new RegistryTweak("NicPowerSavingOff", TweakCategory.Network, Rating.Medium, Rating.Low, true, NicPowerValues),

        new NicAdvancedTweak("NicAdvancedLatency", TweakCategory.Network, Rating.Medium, Rating.Medium, true),

        new RegistryTweak("DeliveryOptimizationOff", TweakCategory.Network, Rating.Low, Rating.Low, false,
            RegValue.Lm(@"SOFTWARE\Policies\Microsoft\Windows\DeliveryOptimization", "DODownloadMode", 0)),

        new RegistryTweak("Smb1Off", TweakCategory.Network, Rating.Low, Rating.Low, true,
            RegValue.Lm(@"SYSTEM\CurrentControlSet\Services\LanmanServer\Parameters", "SMB1", 0)),

        new RegistryTweak("LlmnrOff", TweakCategory.Network, Rating.Low, Rating.Low, false,
            RegValue.Lm(@"SOFTWARE\Policies\Microsoft\Windows NT\DNSClient", "EnableMulticast", 0)),

        // ===================================================== GPU / Pantalla
        new RegistryTweak("GameMode", TweakCategory.Gpu, Rating.Low, Rating.Low, false,
            RegValue.Cu(@"Software\Microsoft\GameBar", "AllowAutoGameMode", 1),
            RegValue.Cu(@"Software\Microsoft\GameBar", "AutoGameModeEnabled", 1)),

        new RegistryTweak("GameDvrOff", TweakCategory.Gpu, Rating.Medium, Rating.Low, false,
            RegValue.Cu(GameConfigStore, "GameDVR_Enabled", 0, stock: 1),
            RegValue.Cu(@"Software\Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled", 0, stock: 1),
            RegValue.Lm(@"SOFTWARE\Policies\Microsoft\Windows\GameDVR", "AllowGameDVR", 0)),

        new RegistryTweak("GameBarOff", TweakCategory.Gpu, Rating.Low, Rating.Low, false,
            RegValue.Cu(@"Software\Microsoft\GameBar", "UseNexusForGameBarEnabled", 0, stock: 1),
            RegValue.Cu(@"Software\Microsoft\GameBar", "ShowStartupPanel", 0)),

        new RegistryTweak("FullscreenOptimizationsOff", TweakCategory.Gpu, Rating.Medium, Rating.Low, false,
            RegValue.Cu(GameConfigStore, "GameDVR_FSEBehaviorMode", 2, stock: 0),
            RegValue.Cu(GameConfigStore, "GameDVR_HonorUserFSEBehaviorMode", 1, stock: 0),
            RegValue.Cu(GameConfigStore, "GameDVR_FSEBehavior", 2, stock: 0),
            RegValue.Cu(GameConfigStore, "GameDVR_DXGIHonorFSEWindowsCompatible", 1, stock: 0)),

        new RegistryTweak("WindowedGameOptimizations", TweakCategory.Gpu, Rating.Low, Rating.Low, false,
            RegValue.CuString(@"Software\Microsoft\DirectX\UserGpuPreferences", "DirectXUserGlobalSettings", "SwapEffectUpgradeEnable=1;")),

        new RegistryTweak("Hags", TweakCategory.Gpu, Rating.Medium, Rating.Medium, true,
            RegValue.Lm(GraphicsDrivers, "HwSchMode", 2)),

        new RegistryTweak("TdrDelay", TweakCategory.Gpu, Rating.Low, Rating.Low, true,
            RegValue.Lm(GraphicsDrivers, "TdrDelay", 10),
            RegValue.Lm(GraphicsDrivers, "TdrDdiDelay", 10)),

        new RegistryTweak("MpoOff", TweakCategory.Gpu, Rating.Low, Rating.Medium, true,
            RegValue.Lm(@"SOFTWARE\Microsoft\Windows\Dwm", "OverlayTestMode", 5)),

        new RegistryTweak("MmcssGamesPriority", TweakCategory.Gpu, Rating.Low, Rating.Low, false,
            RegValue.Lm($@"{SystemProfile}\Tasks\Games", "GPU Priority", 8, stock: 8),
            RegValue.Lm($@"{SystemProfile}\Tasks\Games", "Priority", 6, stock: 2),
            RegValue.LmString($@"{SystemProfile}\Tasks\Games", "Scheduling Category", "High", stock: "Medium"),
            RegValue.LmString($@"{SystemProfile}\Tasks\Games", "SFIO Priority", "High", stock: "Normal")),

        new RegistryTweak("TransparencyOff", TweakCategory.Gpu, Rating.Low, Rating.Low, false,
            RegValue.Cu(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "EnableTransparency", 0, stock: 1))
        { Recommended = false },

        // ============================================ Servicios y telemetría
        new RegistryTweak("TelemetryPolicy", TweakCategory.Services, Rating.Low, Rating.Low, false,
            RegValue.Lm(@"SOFTWARE\Policies\Microsoft\Windows\DataCollection", "AllowTelemetry", 0),
            RegValue.Lm(@"SOFTWARE\Policies\Microsoft\Windows\DataCollection", "DoNotShowFeedbackNotifications", 1)),

        new ServiceTweak("TelemetryServices", TweakCategory.Services, Rating.Medium, Rating.Low, false,
            new ServiceSpec("DiagTrack", 2),
            new ServiceSpec("dmwappushservice", 3)),

        new ScheduledTaskTweak("TelemetryTasks", TweakCategory.Services, Rating.Low, Rating.Low, false,
            @"\Microsoft\Windows\Application Experience\Microsoft Compatibility Appraiser",
            @"\Microsoft\Windows\Application Experience\ProgramDataUpdater",
            @"\Microsoft\Windows\Customer Experience Improvement Program\Consolidator",
            @"\Microsoft\Windows\Customer Experience Improvement Program\UsbCeip"),

        new ServiceTweak("ErrorReportingOff", TweakCategory.Services, Rating.Low, Rating.Low, false,
            new ServiceSpec("WerSvc", 3)),

        new ServiceTweak("DiagnosticServicesOff", TweakCategory.Services, Rating.Low, Rating.Medium, false,
            new ServiceSpec("DPS", 2),
            new ServiceSpec("WdiServiceHost", 3),
            new ServiceSpec("WdiSystemHost", 3)),

        new ServiceTweak("LegacyServicesOff", TweakCategory.Services, Rating.Low, Rating.Low, false,
            new ServiceSpec("Fax", 3),
            new ServiceSpec("RetailDemo", 3),
            new ServiceSpec("WMPNetworkSvc", 3),
            new ServiceSpec("wisvc", 3),
            new ServiceSpec("PhoneSvc", 3)),

        new ServiceTweak("MapsServicesOff", TweakCategory.Services, Rating.Low, Rating.Low, false,
            new ServiceSpec("MapsBroker", 2, StockDelayed: true),
            new ServiceSpec("lfsvc", 3)),

        new ServiceTweak("XboxServicesOff", TweakCategory.Services, Rating.Low, Rating.Medium, false,
            new ServiceSpec("XblAuthManager", 3),
            new ServiceSpec("XblGameSave", 3),
            new ServiceSpec("XboxNetApiSvc", 3),
            new ServiceSpec("XboxGipSvc", 3)),

        new ServiceTweak("SysMainOff", TweakCategory.Services, Rating.Medium, Rating.Low, false,
            new ServiceSpec("SysMain", 2))
        { Recommended = false },

        new ServiceTweak("SearchIndexingOff", TweakCategory.Services, Rating.Low, Rating.Medium, false,
            new ServiceSpec("WSearch", 2, StockDelayed: true)),

        new RegistryTweak("EdgeBackgroundOff", TweakCategory.Services, Rating.Low, Rating.Low, false,
            RegValue.Lm(@"SOFTWARE\Policies\Microsoft\Edge", "StartupBoostEnabled", 0),
            RegValue.Lm(@"SOFTWARE\Policies\Microsoft\Edge", "BackgroundModeEnabled", 0)),

        new RegistryTweak("UpdateNoAutoReboot", TweakCategory.Services, Rating.Low, Rating.Low, false,
            RegValue.Lm($@"{PolicyWindowsUpdate}\AU", "NoAutoRebootWithLoggedOnUsers", 1)),

        new RegistryTweak("UpdateNoDrivers", TweakCategory.Services, Rating.Low, Rating.Low, false,
            RegValue.Lm(PolicyWindowsUpdate, "ExcludeWUDriversInQualityUpdate", 1)),

        // ================================================================ Energía
        new PowerPlanTweak("UltimatePerformance", TweakCategory.Power, Rating.High, Rating.Low, false),

        new RegistryTweak("FastStartupOff", TweakCategory.Power, Rating.Low, Rating.Low, false,
            RegValue.Lm(@"SYSTEM\CurrentControlSet\Control\Session Manager\Power", "HiberbootEnabled", 0, stock: 1)),

        new RegistryTweak("UsbSelectiveSuspendOff", TweakCategory.Power, Rating.Low, Rating.Low, false,
            RegValue.Lm(@"SYSTEM\CurrentControlSet\Services\USB", "DisableSelectiveSuspend", 1)),

        // ================================================== Interfaz y entrada
        new RegistryTweak("MouseAccelOff", TweakCategory.Interface, Rating.Medium, Rating.Low, false,
            RegValue.CuString(@"Control Panel\Mouse", "MouseSpeed", "0", stock: "1"),
            RegValue.CuString(@"Control Panel\Mouse", "MouseThreshold1", "0", stock: "6"),
            RegValue.CuString(@"Control Panel\Mouse", "MouseThreshold2", "0", stock: "10")),

        new RegistryTweak("KeyboardFast", TweakCategory.Interface, Rating.Low, Rating.Low, false,
            RegValue.CuString(@"Control Panel\Keyboard", "KeyboardDelay", "0", stock: "1"),
            RegValue.CuString(@"Control Panel\Keyboard", "KeyboardSpeed", "31", stock: "31")),

        new RegistryTweak("StickyKeysOff", TweakCategory.Interface, Rating.Low, Rating.Low, false,
            RegValue.CuString(@"Control Panel\Accessibility\StickyKeys", "Flags", "506", stock: "510"),
            RegValue.CuString(@"Control Panel\Accessibility\Keyboard Response", "Flags", "122", stock: "126"),
            RegValue.CuString(@"Control Panel\Accessibility\ToggleKeys", "Flags", "58", stock: "62")),

        new RegistryTweak("MenuDelayOff", TweakCategory.Interface, Rating.Low, Rating.Low, false,
            RegValue.CuString(@"Control Panel\Desktop", "MenuShowDelay", "0", stock: "400")),

        new RegistryTweak("AnimationsOff", TweakCategory.Interface, Rating.Low, Rating.Low, false,
            RegValue.CuString(@"Control Panel\Desktop\WindowMetrics", "MinAnimate", "0", stock: "1"),
            RegValue.Cu(ExplorerAdvanced, "TaskbarAnimations", 0, stock: 1)),

        new RegistryTweak("StartupDelayOff", TweakCategory.Interface, Rating.Low, Rating.Low, false,
            RegValue.Cu(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Serialize", "StartupDelayInMSec", 0)),

        new RegistryTweak("ShowFileExtensions", TweakCategory.Interface, Rating.Low, Rating.Low, false,
            RegValue.Cu(ExplorerAdvanced, "HideFileExt", 0, stock: 1),
            RegValue.Cu(ExplorerAdvanced, "Hidden", 1, stock: 2)),

        new RegistryTweak("ExplorerThisPc", TweakCategory.Interface, Rating.Low, Rating.Low, false,
            RegValue.Cu(ExplorerAdvanced, "LaunchTo", 1)),

        new RegistryTweak("SuggestionsAdsOff", TweakCategory.Interface, Rating.Low, Rating.Low, false,
            RegValue.Cu(ContentDelivery, "ContentDeliveryAllowed", 0, stock: 1),
            RegValue.Cu(ContentDelivery, "FeatureManagementEnabled", 0, stock: 1),
            RegValue.Cu(ContentDelivery, "OemPreInstalledAppsEnabled", 0, stock: 1),
            RegValue.Cu(ContentDelivery, "PreInstalledAppsEnabled", 0, stock: 1),
            RegValue.Cu(ContentDelivery, "PreInstalledAppsEverEnabled", 0, stock: 1),
            RegValue.Cu(ContentDelivery, "RotatingLockScreenOverlayEnabled", 0, stock: 1),
            RegValue.Cu(ContentDelivery, "SilentInstalledAppsEnabled", 0, stock: 1),
            RegValue.Cu(ContentDelivery, "SoftLandingEnabled", 0, stock: 1),
            RegValue.Cu(ContentDelivery, "SystemPaneSuggestionsEnabled", 0, stock: 1),
            RegValue.Cu(ContentDelivery, "SubscribedContent-310093Enabled", 0, stock: 1),
            RegValue.Cu(ContentDelivery, "SubscribedContent-338387Enabled", 0, stock: 1),
            RegValue.Cu(ContentDelivery, "SubscribedContent-338388Enabled", 0, stock: 1),
            RegValue.Cu(ContentDelivery, "SubscribedContent-338389Enabled", 0, stock: 1),
            RegValue.Cu(ContentDelivery, "SubscribedContent-353694Enabled", 0, stock: 1),
            RegValue.Cu(ContentDelivery, "SubscribedContent-353696Enabled", 0, stock: 1),
            RegValue.Cu(ContentDelivery, "SubscribedContent-353698Enabled", 0, stock: 1),
            RegValue.Cu(@"Software\Microsoft\Windows\CurrentVersion\UserProfileEngagement", "ScoobeSystemSettingEnabled", 0, stock: 1)),

        new RegistryTweak("WidgetsOff", TweakCategory.Interface, Rating.Low, Rating.Low, false,
            RegValue.Lm(@"SOFTWARE\Policies\Microsoft\Dsh", "AllowNewsAndInterests", 0)),

        new RegistryTweak("CopilotRecallOff", TweakCategory.Interface, Rating.Low, Rating.Low, false,
            RegValue.Cu(@"Software\Policies\Microsoft\Windows\WindowsCopilot", "TurnOffWindowsCopilot", 1),
            RegValue.Lm(@"SOFTWARE\Policies\Microsoft\Windows\WindowsCopilot", "TurnOffWindowsCopilot", 1),
            RegValue.Lm(@"SOFTWARE\Policies\Microsoft\Windows\WindowsAI", "DisableAIDataAnalysis", 1)),

        // ============================================== Privacidad y seguridad
        new RegistryTweak("WebSearchOff", TweakCategory.Privacy, Rating.Low, Rating.Low, false,
            RegValue.Cu(@"Software\Microsoft\Windows\CurrentVersion\Search", "BingSearchEnabled", 0, stock: 1),
            RegValue.Cu(@"Software\Policies\Microsoft\Windows\Explorer", "DisableSearchBoxSuggestions", 1),
            RegValue.Lm(@"SOFTWARE\Policies\Microsoft\Windows\Windows Search", "AllowCortana", 0),
            RegValue.Lm(@"SOFTWARE\Policies\Microsoft\Windows\Windows Search", "DisableWebSearch", 1),
            RegValue.Lm(@"SOFTWARE\Policies\Microsoft\Windows\Windows Search", "ConnectedSearchUseWeb", 0)),

        new RegistryTweak("TrackingOff", TweakCategory.Privacy, Rating.Low, Rating.Low, false,
            RegValue.Cu(ExplorerAdvanced, "Start_TrackProgs", 0, stock: 1),
            RegValue.Cu(ExplorerAdvanced, "Start_TrackDocs", 0, stock: 1)),

        new RegistryTweak("InkTypingOff", TweakCategory.Privacy, Rating.Low, Rating.Low, false,
            RegValue.Cu(@"Software\Microsoft\InputPersonalization", "RestrictImplicitInkCollection", 1, stock: 0),
            RegValue.Cu(@"Software\Microsoft\InputPersonalization", "RestrictImplicitTextCollection", 1, stock: 0),
            RegValue.Cu(@"Software\Microsoft\InputPersonalization\TrainedDataStore", "HarvestContacts", 0, stock: 1),
            RegValue.Cu(@"Software\Microsoft\Personalization\Settings", "AcceptedPrivacyPolicy", 0, stock: 1)),

        new RegistryTweak("CeipOff", TweakCategory.Privacy, Rating.Low, Rating.Low, false,
            RegValue.Lm(@"SOFTWARE\Policies\Microsoft\SQMClient\Windows", "CEIPEnable", 0)),

        new RegistryTweak("AppCompatInventoryOff", TweakCategory.Privacy, Rating.Low, Rating.Low, false,
            RegValue.Lm(@"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "AITEnable", 0),
            RegValue.Lm(@"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "DisableInventory", 1),
            RegValue.Lm(@"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "DisableUAR", 1),
            RegValue.Lm(@"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "DisablePCA", 1)),

        new RegistryTweak("SettingSyncOff", TweakCategory.Privacy, Rating.Low, Rating.Low, false,
            RegValue.Lm(@"SOFTWARE\Policies\Microsoft\Windows\SettingSync", "DisableSettingSync", 2),
            RegValue.Lm(@"SOFTWARE\Policies\Microsoft\Windows\SettingSync", "DisableSettingSyncUserOverride", 1)),

        new RegistryTweak("PrivacyAdsActivity", TweakCategory.Privacy, Rating.Low, Rating.Low, false,
            RegValue.Cu(@"Software\Microsoft\Windows\CurrentVersion\AdvertisingInfo", "Enabled", 0, stock: 1),
            RegValue.Lm(PolicySystem, "EnableActivityFeed", 0),
            RegValue.Lm(PolicySystem, "PublishUserActivities", 0),
            RegValue.Lm(PolicySystem, "UploadUserActivities", 0)),

        new RegistryTweak("ClipboardSyncOff", TweakCategory.Privacy, Rating.Low, Rating.Low, false,
            RegValue.Lm(PolicySystem, "AllowCrossDeviceClipboard", 0)),

        new RegistryTweak("RemoteAssistanceOff", TweakCategory.Privacy, Rating.Low, Rating.Low, false,
            RegValue.Lm(@"SYSTEM\CurrentControlSet\Control\Remote Assistance", "fAllowToGetHelp", 0, stock: 1),
            RegValue.Lm(@"SYSTEM\CurrentControlSet\Control\Remote Assistance", "fAllowFullControl", 0, stock: 1)),

        new RegistryTweak("BackgroundAppsOff", TweakCategory.Privacy, Rating.Medium, Rating.Medium, false,
            RegValue.Lm(@"SOFTWARE\Policies\Microsoft\Windows\AppPrivacy", "LetAppsRunInBackground", 2),
            RegValue.Cu(@"Software\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications", "GlobalUserDisabled", 1, stock: 0)),

        new RegistryTweak("LocationOff", TweakCategory.Privacy, Rating.Low, Rating.Medium, false,
            RegValue.Lm(@"SOFTWARE\Policies\Microsoft\Windows\LocationAndSensors", "DisableLocation", 1)),

        // ======================================================== Almacenamiento
        new RegistryTweak("NtfsLastAccessOff", TweakCategory.Storage, Rating.Low, Rating.Low, true,
            RegValue.Lm(@"SYSTEM\CurrentControlSet\Control\FileSystem", "NtfsDisableLastAccessUpdate", 1, stock: 0x80000002)),

        new DelegateTweak("HibernateOff", TweakCategory.Storage, Rating.Low, Rating.Low, false,
            isActive: () => RegistryAccess.ReadOrNull(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Power", "HibernateEnabled") is int enabled && enabled == 0,
            apply: () => Shell.Tool("powercfg.exe", 30000, "/hibernate", "off"),
            revert: () => Shell.Tool("powercfg.exe", 30000, "/hibernate", "on")),

        // DISM cambia el estado pero el valor del registro que lo refleja puede no actualizarse hasta reiniciar, así que se
        // escribe también a mano (es el método documentado) para que el estado se vea de inmediato.
        new DelegateTweak("ReservedStorageOff", TweakCategory.Storage, Rating.Low, Rating.Low, true,
            isActive: () => RegistryAccess.ReadOrNull(RegistryHive.LocalMachine, ReserveManagerKey, "ShippedWithReserves") is int reserved && reserved == 0,
            apply: () => SetReservedStorage(enabled: false),
            revert: () => SetReservedStorage(enabled: true)),
    };

    /// <summary>
    /// TcpAckFrequency / TCPNoDelay / TcpDelAckTicks se leen por interfaz (no existe una clave global):
    /// se generan para cada adaptador de red que tiene dirección IP asignada.
    /// </summary>
    private static IReadOnlyList<RegValue> TcpInterfaceValues()
    {
        var values = new List<RegValue>();
        foreach (var guid in RegistryAccess.SubKeyNames(RegistryHive.LocalMachine, TcpInterfaces))
        {
            var path = $@"{TcpInterfaces}\{guid}";
            if (!HasIpAddress(path))
                continue;

            values.Add(RegValue.Lm(path, "TcpAckFrequency", 1));
            values.Add(RegValue.Lm(path, "TCPNoDelay", 1));
            values.Add(RegValue.Lm(path, "TcpDelAckTicks", 0));
        }

        return values;
    }

    /// <summary>
    /// PnPCapabilities = 24 desmarca "Permitir que el equipo apague este dispositivo para ahorrar energía"
    /// (y la reactivación por red) en los adaptadores físicos Ethernet y Wi-Fi.
    /// </summary>
    private static IReadOnlyList<RegValue> NicPowerValues()
    {
        var values = new List<RegValue>();
        foreach (var name in RegistryAccess.SubKeyNames(RegistryHive.LocalMachine, NetworkClass))
        {
            if (!int.TryParse(name, out _))
                continue; // solo las subclaves numéricas (0000, 0001…)

            var path = $@"{NetworkClass}\{name}";
            if (RegistryAccess.ReadOrNull(RegistryHive.LocalMachine, path, "NetCfgInstanceId") is null)
                continue;

            var mediaType = ToInt(RegistryAccess.ReadOrNull(RegistryHive.LocalMachine, path, "*PhysicalMediaType"));
            var ifType = ToInt(RegistryAccess.ReadOrNull(RegistryHive.LocalMachine, path, "*IfType"));

            // 14 = Ethernet 802.3, 9 = Wi-Fi nativo; IfType 6 = Ethernet, 71 = Wi-Fi. Los adaptadores virtuales no tienen estos valores.
            var physical = mediaType is 9 or 14 || ifType is 6 or 71;
            if (physical)
                values.Add(RegValue.Lm(path, "PnPCapabilities", 24));
        }

        return values;
    }

    private static int ToInt(object? value) =>
        value is null ? -1 : int.TryParse(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture), out var n) ? n : -1;

    private static bool HasIpAddress(string interfacePath)
    {
        static bool IsReal(string? ip) => !string.IsNullOrWhiteSpace(ip) && ip != "0.0.0.0";

        if (RegistryAccess.ReadOrNull(RegistryHive.LocalMachine, interfacePath, "DhcpIPAddress") is string dhcp && IsReal(dhcp))
            return true;

        return RegistryAccess.ReadOrNull(RegistryHive.LocalMachine, interfacePath, "IPAddress") is string[] statics
               && statics.Any(IsReal);
    }
}
