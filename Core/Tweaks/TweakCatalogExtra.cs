using Microsoft.Win32;
using WinForge.Core.Common;

namespace WinForge.Core.Tweaks;

/// <summary>Más optimizaciones (la mayoría de CPU/memoria, red, privacidad y comodidad). Mismas reglas: reversibles y con el estado leído del sistema.</summary>
internal static class TweakCatalogExtra
{
    private const string ExplorerAdvanced = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
    private const string FileSystem = @"SYSTEM\CurrentControlSet\Control\FileSystem";
    private const string PolicyCloudContent = @"SOFTWARE\Policies\Microsoft\Windows\CloudContent";

    public static IReadOnlyList<TweakBase> Create() => new List<TweakBase>
    {
        // ================================================ CPU y memoria
        new RegistryTweak("FaultTolerantHeapOff", TweakCategory.Kernel, Rating.Low, Rating.Low, true,
            RegValue.Lm(@"SOFTWARE\Microsoft\FTH", "Enabled", 0, stock: 1)),

        new RegistryTweak("WpbtOff", TweakCategory.Kernel, Rating.Low, Rating.Low, true,
            RegValue.Lm(@"SYSTEM\CurrentControlSet\Control\Session Manager", "DisableWpbtExecution", 1)),

        new PowerSettingTweak("CoreParkingOff", TweakCategory.Kernel, Rating.Medium, Rating.Medium, false,
            subgroup: "SUB_PROCESSOR", setting: "CPMINCORES", tweakValue: 100, stockValue: 0)
        { Recommended = false },

        // ================================================ Red
        new RegistryTweak("QosReserveOff", TweakCategory.Network, Rating.Low, Rating.Low, false,
            RegValue.Lm(@"SOFTWARE\Policies\Microsoft\Windows\Psched", "NonBestEffortLimit", 0)),

        new RegistryTweak("WifiSenseOff", TweakCategory.Network, Rating.Low, Rating.Low, false,
            RegValue.Lm(@"SOFTWARE\Microsoft\WcmSvc\wifinetworkmanager\config", "AutoConnectAllowedOEM", 0, stock: 1)),

        new DelegateTweak("RscOff", TweakCategory.Network, Rating.Low, Rating.Medium, false,
            isActive: () => Shell.Ps("(Get-NetOffloadGlobalSetting).ReceiveSegmentCoalescing").Equals("Disabled", StringComparison.OrdinalIgnoreCase),
            apply: () => Shell.Ps("Set-NetOffloadGlobalSetting -ReceiveSegmentCoalescing Disabled"),
            revert: () => Shell.Ps("Set-NetOffloadGlobalSetting -ReceiveSegmentCoalescing Enabled"))
        { Recommended = false },

        // ================================================ Energía
        new PowerSettingTweak("PcieAspmOff", TweakCategory.Power, Rating.Low, Rating.Medium, false,
            subgroup: "SUB_PCIEXPRESS", setting: "ASPM", tweakValue: 0, stockValue: 2)
        { Recommended = false },

        new PowerSettingTweak("UsbLpmOff", TweakCategory.Power, Rating.Low, Rating.Medium, false,
            subgroup: "2a737441-1930-4402-8d77-b2bebba308a3", setting: "d4e98f31-5ffe-4ce1-be31-1b38b384c009", tweakValue: 0, stockValue: 2)
        { Recommended = false },

        // ================================================ Servicios
        new ServiceTweak("PcaSvcOff", TweakCategory.Services, Rating.Low, Rating.Medium, false,
            new ServiceSpec("PcaSvc", 3))
        { Recommended = false },

        new RegistryTweak("OneDriveOff", TweakCategory.Services, Rating.Low, Rating.Medium, false,
            RegValue.Lm(@"SOFTWARE\Policies\Microsoft\Windows\OneDrive", "DisableFileSyncNGSC", 1))
        { Recommended = false },

        // ================================================ Interfaz
        new RegistryTweak("AudioDuckingOff", TweakCategory.Interface, Rating.Low, Rating.Low, false,
            RegValue.Cu(@"Software\Microsoft\Multimedia\Audio", "UserDuckingPreference", 3, stock: 1)),

        new RegistryTweak("SearchHighlightsOff", TweakCategory.Interface, Rating.Low, Rating.Low, false,
            RegValue.Cu(@"Software\Microsoft\Windows\CurrentVersion\SearchSettings", "IsDynamicSearchBoxEnabled", 0, stock: 1)),

        new RegistryTweak("TaskbarDeclutter", TweakCategory.Interface, Rating.Low, Rating.Low, false,
            RegValue.Cu(ExplorerAdvanced, "ShowTaskViewButton", 0, stock: 1),
            RegValue.Cu(ExplorerAdvanced, "TaskbarDa", 0, stock: 1),
            RegValue.Cu(ExplorerAdvanced, "TaskbarMn", 0, stock: 1))
        { Recommended = false },

        new RegistryTweak("EndTaskTaskbar", TweakCategory.Interface, Rating.Low, Rating.Low, false,
            RegValue.Cu($@"{ExplorerAdvanced}\TaskbarDeveloperSettings", "TaskbarEndTask", 1, stock: 0)),

        new RegistryTweak("BluetoothAbsoluteVolumeOff", TweakCategory.Interface, Rating.Low, Rating.Low, true,
            RegValue.Lm(@"SYSTEM\CurrentControlSet\Control\Bluetooth\Audio\AVRCP\CT", "DisableAbsoluteVolume", 1, stock: 0))
        { Recommended = false },

        new RegistryTweak("ShakeOff", TweakCategory.Interface, Rating.Low, Rating.Low, false,
            RegValue.Cu(ExplorerAdvanced, "DisallowShaking", 1, stock: 0)),

        new RegistryTweak("ExplorerFolderTypeOff", TweakCategory.Interface, Rating.Low, Rating.Low, false,
            RegValue.CuString(@"Software\Classes\Local Settings\Software\Microsoft\Windows\Shell\Bags\AllFolders\Shell", "FolderType", "NotSpecified")),

        new RegistryTweak("AutoplayOff", TweakCategory.Interface, Rating.Low, Rating.Low, false,
            RegValue.Cu(@"Software\Microsoft\Windows\CurrentVersion\Explorer\AutoplayHandlers", "DisableAutoplay", 1, stock: 0)),

        new RegistryTweak("ConsumerFeaturesOff", TweakCategory.Interface, Rating.Low, Rating.Low, false,
            RegValue.Lm(PolicyCloudContent, "DisableWindowsConsumerFeatures", 1),
            RegValue.Lm(PolicyCloudContent, "DisableSoftLanding", 1),
            RegValue.Lm(PolicyCloudContent, "DisableWindowsSpotlightFeatures", 1)),

        // ================================================ Privacidad
        new RegistryTweak("ClipboardHistoryOff", TweakCategory.Privacy, Rating.Low, Rating.Low, false,
            RegValue.Cu(@"Software\Microsoft\Clipboard", "EnableClipboardHistory", 0),
            RegValue.Lm(@"SOFTWARE\Policies\Microsoft\Windows\System", "AllowClipboardHistory", 0)),

        new RegistryTweak("FeedbackPromptsOff", TweakCategory.Privacy, Rating.Low, Rating.Low, false,
            RegValue.Cu(@"Software\Microsoft\Siuf\Rules", "NumberOfSIUFInPeriod", 0),
            RegValue.Cu(@"Software\Microsoft\Siuf\Rules", "PeriodInNanoSeconds", 0)),

        new RegistryTweak("AutoRestartSignOnOff", TweakCategory.Privacy, Rating.Low, Rating.Low, false,
            RegValue.Lm(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "DisableAutomaticRestartSignOn", 1)),

        // ================================================ Almacenamiento
        new RegistryTweak("LongPathsEnabled", TweakCategory.Storage, Rating.Low, Rating.Low, false,
            RegValue.Lm(FileSystem, "LongPathsEnabled", 1, stock: 0))
        { Recommended = false },

        new RegistryTweak("Ntfs8dot3Off", TweakCategory.Storage, Rating.Low, Rating.Low, true,
            RegValue.Lm(FileSystem, "NtfsDisable8dot3NameCreation", 1, stock: 2))
        { Recommended = false },
    };
}
