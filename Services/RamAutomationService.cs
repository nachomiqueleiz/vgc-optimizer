using WinForge.Core.Common;
using WinForge.Core.Memory;
using WinForge.Localization;

namespace WinForge.Services;

/// <summary>Une el MemoryCleaner con la configuración persistida: arranca/para la limpieza periódica e inteligente.</summary>
public sealed class RamAutomationService : IDisposable
{
    public MemoryCleaner Cleaner { get; } = new();

    /// <summary>Se dispara en un hilo de fondo tras cada limpieza (manual, periódica o inteligente).</summary>
    public event Action<CleanResult>? Cleaned;

    public RamAutomationService()
    {
        Cleaner.Cleaned += result =>
        {
            ChangeLog.Info(LocalizationManager.T("Log.RamCleaned",
                LocalizationManager.T($"Ram.Trigger.{result.Trigger}"),
                ByteFormat.Format(result.FreedBytes),
                (long)result.Duration.TotalMilliseconds));
            Cleaned?.Invoke(result);
        };

        Cleaner.Faulted += ex => ChangeLog.Error(LocalizationManager.T("Log.RamFailed", ex.Message));
    }

    /// <summary>Aplica la configuración: reinicia los bucles según los interruptores.</summary>
    public void Apply(RamSettings settings)
    {
        Cleaner.SkipForegroundProcess = settings.SkipForeground;
        Cleaner.SetExcludedProcesses(settings.ExcludedProcesses.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

        var targets = (CleanTargets)settings.Targets;
        if (targets == CleanTargets.None)
            targets = CleanTargets.Standard;

        Cleaner.StopPeriodic();
        Cleaner.StopSmart();

        if (settings.PeriodicEnabled)
        {
            var minutes = Math.Clamp(settings.PeriodicMinutes, 1, 24 * 60);
            Cleaner.StartPeriodic(TimeSpan.FromMinutes(minutes), targets);
        }

        if (settings.SmartEnabled)
        {
            Cleaner.StartSmart(new SmartCleanSettings
            {
                StandbyThresholdBytes = (ulong)Math.Max(1, settings.StandbyThresholdGb) * 1024UL * 1024UL * 1024UL,
                MinFreePercent = Math.Clamp(settings.FreeBelowPercent, 1, 90),
                Cooldown = TimeSpan.FromSeconds(Math.Max(10, settings.CooldownSeconds)),
                Targets = targets,
            });
        }
    }

    public void Dispose() => Cleaner.Dispose();
}
