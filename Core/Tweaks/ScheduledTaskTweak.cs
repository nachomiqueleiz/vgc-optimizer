using System.Text.RegularExpressions;
using WinForge.Core.Common;

namespace WinForge.Core.Tweaks;

/// <summary>Deshabilita tareas programadas (p. ej. las de telemetría). El estado se lee del XML de la tarea, que no depende del idioma.</summary>
public sealed class ScheduledTaskTweak : TweakBase
{
    private readonly string[] _tasks;

    public ScheduledTaskTweak(string id, TweakCategory category, Rating impact, Rating risk, bool requiresReboot,
        params string[] taskPaths)
        : base(id, category, impact, risk, requiresReboot)
    {
        _tasks = taskPaths;
    }

    /// <summary>null = la tarea no existe; true/false = habilitada/deshabilitada.</summary>
    private static bool? ReadEnabled(string taskPath)
    {
        var result = ProcessRunner.RunTool("schtasks.exe", "/Query", "/TN", taskPath, "/XML");
        if (!result.Success)
            return null;

        // Solo el bloque <Settings>: los disparadores también pueden llevar su propio <Enabled>.
        var settings = Regex.Match(result.StdOut, @"<Settings>.*?</Settings>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        var scope = settings.Success ? settings.Value : result.StdOut;
        return !Regex.IsMatch(scope, @"<Enabled>\s*false\s*</Enabled>", RegexOptions.IgnoreCase);
    }

    private static void SetEnabled(string taskPath, bool enabled)
    {
        var result = ProcessRunner.RunTool("schtasks.exe", "/Change", "/TN", taskPath, enabled ? "/Enable" : "/Disable");
        if (!result.Success)
            throw new InvalidOperationException($"schtasks {(enabled ? "/Enable" : "/Disable")} {taskPath}: {result.Output}");
    }

    public override bool IsActive()
    {
        foreach (var task in _tasks)
        {
            if (ReadEnabled(task) == true)
                return false;
        }

        return true;
    }

    public override void Apply()
    {
        var existing = _tasks.Select(t => (Task: t, Enabled: ReadEnabled(t))).Where(x => x.Enabled.HasValue).ToList();
        if (existing.Count == 0)
            throw new TweakNotApplicableException("None of the scheduled tasks exist on this system.");

        if (!OriginalStore.Has(Id) && !IsActive())
        {
            OriginalStore.Set(Id, string.Join("\n",
                existing.Select(x => $"{x.Task}|{(x.Enabled == true ? 1 : 0)}")));
        }

        var errors = new List<string>();
        foreach (var (task, enabled) in existing)
        {
            if (enabled != true)
                continue;

            try
            {
                SetEnabled(task, false);
            }
            catch (Exception ex)
            {
                errors.Add(ex.Message);
            }
        }

        if (errors.Count > 0)
            throw new InvalidOperationException(string.Join(" | ", errors));
    }

    public override void Revert()
    {
        var wasEnabled = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        if (OriginalStore.TryGet(Id, out var raw))
        {
            foreach (var line in raw.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var separator = line.LastIndexOf('|');
                if (separator > 0)
                    wasEnabled[line[..separator]] = line[(separator + 1)..] == "1";
            }
        }

        var errors = new List<string>();
        foreach (var task in _tasks)
        {
            if (ReadEnabled(task) is null)
                continue;

            // Sin copia: por defecto estas tareas vienen habilitadas en Windows.
            var shouldEnable = !wasEnabled.TryGetValue(task, out var original) || original;
            if (!shouldEnable)
                continue;

            try
            {
                SetEnabled(task, true);
            }
            catch (Exception ex)
            {
                errors.Add(ex.Message);
            }
        }

        OriginalStore.Remove(Id);

        if (errors.Count > 0)
            throw new InvalidOperationException(string.Join(" | ", errors));
    }
}
