using System.IO;
using System.Text.Json;
using WinForge.Core.Common;
using WinForge.Core.Tweaks;
using WinForge.Localization;
using WinForge.Services;

namespace WinForge.Core.Profiles;

public sealed record ProfileApplyResult(int Applied, int Reverted, int Failed, bool NeedsReboot);

/// <summary>Perfiles integrados + perfiles de usuario en %AppData%\VGC Optimizer\profiles\*.json (crear, editar, exportar, importar).</summary>
public sealed class ProfileService
{
    public const string GamingId = "gaming";
    public const string ProductivityId = "productivity";
    public const string StockId = "stock";
    public const string MaxId = "max";
    public const string AllId = "all";
    public const string StreamingId = "streaming";
    public const string NotebookId = "notebook";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly TweakService _tweaks;
    private readonly RamAutomationService _ram;

    public ProfileService(TweakService tweaks, RamAutomationService ram)
    {
        _tweaks = tweaks;
        _ram = ram;
        BuiltIns = CreateBuiltIns(tweaks);
    }

    public static string ProfilesDirectory => Path.Combine(SettingsService.DataDirectory, "profiles");

    // --------------------------------------------------------------- carga

    public IReadOnlyList<Profile> BuiltIns { get; }

    /// <summary>Integrados primero y después los de usuario (ordenados por nombre).</summary>
    public List<Profile> LoadAll()
    {
        var all = new List<Profile>(BuiltIns);
        var users = new List<Profile>();

        try
        {
            if (Directory.Exists(ProfilesDirectory))
            {
                foreach (var file in Directory.EnumerateFiles(ProfilesDirectory, "*.json"))
                {
                    try
                    {
                        users.Add(ReadProfile(File.ReadAllText(file)));
                    }
                    catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException)
                    {
                        ChangeLog.Warning(LocalizationManager.T("Log.ProfileSkipped", Path.GetFileName(file), ex.Message));
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ChangeLog.Warning(ex.Message);
        }

        all.AddRange(users.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase));
        return all;
    }

    // ------------------------------------------------------------ escritura

    public void Save(Profile profile)
    {
        if (profile.IsBuiltIn)
            throw new InvalidOperationException("Built-in profiles cannot be modified.");

        Directory.CreateDirectory(ProfilesDirectory);
        File.WriteAllText(Path.Combine(ProfilesDirectory, $"{profile.Id}.json"), JsonSerializer.Serialize(profile, JsonOptions));
    }

    public void Delete(Profile profile)
    {
        if (profile.IsBuiltIn)
            return;

        var path = Path.Combine(ProfilesDirectory, $"{profile.Id}.json");
        if (File.Exists(path))
            File.Delete(path);
    }

    public void Export(Profile profile, string path)
    {
        var copy = new Profile
        {
            Id = profile.Id,
            Name = profile.DisplayName,
            Description = profile.DisplayDescription,
            TweakIds = profile.TweakIds,
            Ram = profile.Ram,
            RevertAll = profile.RevertAll,
        };

        File.WriteAllText(path, JsonSerializer.Serialize(copy, JsonOptions));
    }

    /// <summary>Importa un perfil .json; siempre se guarda como perfil de usuario con un Id nuevo.</summary>
    public Profile Import(string path)
    {
        Profile profile;
        try
        {
            profile = ReadProfile(File.ReadAllText(path));
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException(ex.Message, ex);
        }

        profile.Id = Guid.NewGuid().ToString("N");
        Save(profile);
        return profile;
    }

    private Profile ReadProfile(string json)
    {
        var profile = JsonSerializer.Deserialize<Profile>(json) ?? throw new InvalidDataException("Empty profile.");
        if (string.IsNullOrWhiteSpace(profile.Name))
            throw new InvalidDataException("The profile has no name.");

        profile.IsBuiltIn = false;
        profile.NameKey = null;
        profile.DescriptionKey = null;
        profile.TweakIds = (profile.TweakIds ?? new List<string>())
            .Where(id => _tweaks.Find(id) is not null)
            .Distinct()
            .ToList();

        if (string.IsNullOrWhiteSpace(profile.Id))
            profile.Id = Guid.NewGuid().ToString("N");

        return profile;
    }

    // -------------------------------------------------------------- aplicar

    /// <summary>Aplica el perfil. Es bloqueante (ejecuta procesos): llamar desde un hilo de fondo.</summary>
    public ProfileApplyResult Apply(Profile profile)
    {
        int applied = 0, reverted = 0, failed = 0;
        var needsReboot = false;

        if (profile.RevertAll)
        {
            foreach (var tweak in _tweaks.All.Where(_tweaks.HasBackup).ToList())
            {
                if (_tweaks.Revert(tweak).Success)
                {
                    reverted++;
                    needsReboot |= tweak.RequiresReboot;
                }
                else
                {
                    failed++;
                }
            }
        }
        else
        {
            var wanted = new HashSet<string>(profile.TweakIds, StringComparer.Ordinal);
            foreach (var tweak in _tweaks.All)
            {
                if (wanted.Contains(tweak.Id))
                {
                    if (_tweaks.SafeIsActive(tweak))
                        continue;

                    var result = _tweaks.Apply(tweak);
                    if (result.Success)
                    {
                        applied++;
                        needsReboot |= tweak.RequiresReboot;
                    }
                    else if (!result.NotApplicable)
                    {
                        failed++;
                    }
                }
                else if (_tweaks.HasBackup(tweak))
                {
                    // Solo se revierte lo que WinForge activó: nunca se toca lo que el usuario ya tenía configurado.
                    if (_tweaks.Revert(tweak).Success)
                    {
                        reverted++;
                        needsReboot |= tweak.RequiresReboot;
                    }
                    else
                    {
                        failed++;
                    }
                }
            }
        }

        ApplyRam(profile);
        MarkApplied(profile, applied, reverted, failed);
        return new ProfileApplyResult(applied, reverted, failed, needsReboot);
    }

    /// <summary>Aplica la parte del Motor de RAM del perfil (si la tiene).</summary>
    public void ApplyRam(Profile profile)
    {
        if (profile.Ram is null)
            return;

        SettingsService.Current.Ram = profile.Ram.Clone();
        _ram.Apply(SettingsService.Current.Ram);
        SettingsService.Save();
    }

    /// <summary>true si el perfil trae una configuración de RAM distinta de la que hay ahora (hay algo que proponer).</summary>
    public bool RamDiffers(Profile profile) =>
        profile.Ram is not null
        && JsonSerializer.Serialize(profile.Ram) != JsonSerializer.Serialize(SettingsService.Current.Ram);

    /// <summary>Anota el perfil como el último aplicado y lo deja en el registro de cambios.</summary>
    public void MarkApplied(Profile profile, int applied, int reverted, int failed)
    {
        SettingsService.Current.ActiveProfileId = profile.Id;
        SettingsService.Save();

        ChangeLog.Info(LocalizationManager.T("Log.ProfileApplied", profile.DisplayName, applied, reverted, failed));
    }

    /// <summary>Quita la marca de "perfil aplicado" (para dejar la app sin ningún perfil). No deshace ningún tweak: eso se hace con el perfil «Windows Stock».</summary>
    public void ClearActive()
    {
        if (SettingsService.Current.ActiveProfileId is null)
            return;

        SettingsService.Current.ActiveProfileId = null;
        SettingsService.Save();
        ChangeLog.Info(LocalizationManager.T("Log.ProfileCleared"));
    }

    // ----------------------------------------------------------- integrados

    private static IReadOnlyList<Profile> CreateBuiltIns(TweakService tweaks)
    {
        var gaming = new Profile
        {
            Id = GamingId,
            IsBuiltIn = true,
            NameKey = "Profiles.Gaming",
            DescriptionKey = "Profiles.GamingDesc",
            TweakIds = new List<string>
            {
                "DisableDynamicTick", "NoPlatformClock", "GlobalTimerResolution", "PowerThrottlingOff", "ForegroundPriority",
                "MmcssResponsiveness", "FastShutdown",
                "NagleOff", "NetworkThrottlingOff", "TcpPortsTimeWait", "NicPowerSavingOff", "DeliveryOptimizationOff",
                "GameMode", "GameDvrOff", "GameBarOff", "FullscreenOptimizationsOff", "WindowedGameOptimizations", "TdrDelay",
                "MmcssGamesPriority",
                "TelemetryPolicy", "TelemetryServices", "TelemetryTasks", "ErrorReportingOff", "LegacyServicesOff",
                "MapsServicesOff", "EdgeBackgroundOff", "UpdateNoAutoReboot", "UpdateNoDrivers",
                "UltimatePerformance", "FastStartupOff", "UsbSelectiveSuspendOff",
                "MouseAccelOff", "KeyboardFast", "StickyKeysOff", "MenuDelayOff", "StartupDelayOff", "SuggestionsAdsOff",
                "PrivacyAdsActivity", "NtfsLastAccessOff", "ReservedStorageOff",
            },
            Ram = new RamSettings { SmartEnabled = true, StandbyThresholdGb = 4, FreeBelowPercent = 15, CooldownSeconds = 60, SkipForeground = true },
        };

        var productivity = new Profile
        {
            Id = ProductivityId,
            IsBuiltIn = true,
            NameKey = "Profiles.Productivity",
            DescriptionKey = "Profiles.ProductivityDesc",
            TweakIds = new List<string>
            {
                "NoPlatformClock", "FastShutdown", "DeliveryOptimizationOff", "GameDvrOff",
                "TelemetryPolicy", "TelemetryServices", "TelemetryTasks", "ErrorReportingOff", "LegacyServicesOff",
                "MapsServicesOff", "EdgeBackgroundOff", "UpdateNoAutoReboot", "FastStartupOff",
                "StickyKeysOff", "MenuDelayOff", "StartupDelayOff", "ShowFileExtensions", "ExplorerThisPc",
                "SuggestionsAdsOff", "WidgetsOff", "CopilotRecallOff",
                "WebSearchOff", "TrackingOff", "InkTypingOff", "CeipOff", "AppCompatInventoryOff", "SettingSyncOff",
                "PrivacyAdsActivity", "ClipboardSyncOff", "RemoteAssistanceOff", "Smb1Off", "LlmnrOff",
            },
            Ram = new RamSettings(),
        };

        // "Máximo": todo lo recomendado (riesgo bajo). Se calcula del catálogo, así incluye automáticamente los tweaks nuevos.
        var max = new Profile
        {
            Id = MaxId,
            IsBuiltIn = true,
            NameKey = "Profiles.Max",
            DescriptionKey = "Profiles.MaxDesc",
            TweakIds = tweaks.All.Where(t => t.Recommended).Select(t => t.Id).ToList(),
            Ram = new RamSettings { SmartEnabled = true, StandbyThresholdGb = 4, FreeBelowPercent = 15, CooldownSeconds = 60, SkipForeground = true },
        };

        // "Todo": absolutamente todos los tweaks, incluidos los de riesgo medio/alto. Pide confirmación.
        var everything = new Profile
        {
            Id = AllId,
            IsBuiltIn = true,
            NameKey = "Profiles.All",
            DescriptionKey = "Profiles.AllDesc",
            ConfirmKey = "Profiles.ConfirmAll",
            TweakIds = tweaks.All.Select(t => t.Id).ToList(),
            Ram = new RamSettings { SmartEnabled = true, StandbyThresholdGb = 4, FreeBelowPercent = 15, CooldownSeconds = 60, SkipForeground = true },
        };

        var stock = new Profile
        {
            Id = StockId,
            IsBuiltIn = true,
            NameKey = "Profiles.Stock",
            DescriptionKey = "Profiles.StockDesc",
            RevertAll = true,
            Ram = new RamSettings(),
        };

        // "Streaming": estabilidad y latencia constantes mientras se juega y se emite; sin reinicios sorpresa y sin que Windows baje el audio.
        var streaming = new Profile
        {
            Id = StreamingId,
            IsBuiltIn = true,
            NameKey = "Profiles.Streaming",
            DescriptionKey = "Profiles.StreamingDesc",
            TweakIds = new List<string>
            {
                "GlobalTimerResolution", "PowerThrottlingOff", "ForegroundPriority", "MmcssResponsiveness",
                "NagleOff", "NetworkThrottlingOff", "NicPowerSavingOff", "DeliveryOptimizationOff", "QosReserveOff",
                "GameMode", "GameBarOff", "MmcssGamesPriority",
                "TelemetryPolicy", "TelemetryServices", "TelemetryTasks", "ErrorReportingOff", "EdgeBackgroundOff",
                "UpdateNoAutoReboot", "UpdateNoDrivers", "FastStartupOff", "UsbSelectiveSuspendOff", "UltimatePerformance",
                "MouseAccelOff", "AudioDuckingOff", "FeedbackPromptsOff", "ConsumerFeaturesOff",
            },
            Ram = new RamSettings { SmartEnabled = true, StandbyThresholdGb = 4, FreeBelowPercent = 15, CooldownSeconds = 60, SkipForeground = true },
        };

        // "Portátil": todo lo que mejora sin vaciar la batería ni calentar de más (sin plan de máximo rendimiento, sin tocar el ahorro de energía de red/USB/PCIe).
        var notebook = new Profile
        {
            Id = NotebookId,
            IsBuiltIn = true,
            NameKey = "Profiles.Notebook",
            DescriptionKey = "Profiles.NotebookDesc",
            TweakIds = new List<string>
            {
                "GameDvrOff", "GameMode", "GameBarOff",
                "TelemetryPolicy", "TelemetryServices", "TelemetryTasks", "ErrorReportingOff", "LegacyServicesOff", "MapsServicesOff",
                "EdgeBackgroundOff", "UpdateNoAutoReboot", "DeliveryOptimizationOff",
                "MouseAccelOff", "StickyKeysOff", "MenuDelayOff", "StartupDelayOff", "ShowFileExtensions",
                "SuggestionsAdsOff", "SearchHighlightsOff", "ConsumerFeaturesOff", "ClipboardSyncOff", "FeedbackPromptsOff", "AutoRestartSignOnOff",
                "WebSearchOff", "TrackingOff", "CeipOff", "AppCompatInventoryOff", "PrivacyAdsActivity",
            },
            Ram = new RamSettings(),
        };

        return new[] { gaming, streaming, productivity, notebook, max, everything, stock };
    }
}
