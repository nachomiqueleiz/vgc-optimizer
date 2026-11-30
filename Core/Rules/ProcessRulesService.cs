using System.Diagnostics;
using WinForge.Core.Common;
using WinForge.Core.Memory;
using WinForge.Core.Platform;
using WinForge.Localization;
using WinForge.Services;

namespace WinForge.Core.Rules;

/// <summary>
/// Reglas permanentes por programa (prioridad, núcleos de CPU, modo eficiencia) y equilibrio automático:
/// si un programa en segundo plano acapara la CPU durante unos segundos se le baja la prioridad y se le devuelve
/// cuando se calma o cuando pasa a primer plano (equivalente al ProBalance de Process Lasso).
/// </summary>
public sealed class ProcessRulesService : IDisposable
{
    private static readonly HashSet<string> Protected = new(StringComparer.OrdinalIgnoreCase)
    {
        "Idle", "System", "Registry", "smss", "csrss", "wininit", "winlogon", "services", "lsass", "dwm", "fontdrvhost",
        "audiodg", "explorer", "svchost", "Memory Compression", "MsMpEng", "SecurityHealthService", "VGCOptimizer",
    };

    private readonly object _gate = new();
    private readonly ProcessSampler _sampler = new();
    private readonly Dictionary<int, DateTime> _ruleApplied = new();
    private readonly Dictionary<int, int> _overCount = new();
    private readonly Dictionary<int, ProcessPriorityClass> _lowered = new();

    private System.Threading.Timer? _timer;
    private ProcessSettings _settings = new();
    private int _ticking;

    /// <summary>Se dispara cuando el equilibrio automático baja o devuelve la prioridad a un programa (hilo de fondo).</summary>
    public event Action<string>? Balanced;

    public void Apply(ProcessSettings settings)
    {
        lock (_gate)
        {
            RestoreBalanced();
            _settings = settings;
            _ruleApplied.Clear();

            _timer?.Dispose();
            _timer = null;

            var active = settings.Rules.Any(r => r.Enabled) || settings.BalanceEnabled;
            if (active)
            {
                var interval = TimeSpan.FromSeconds(settings.BalanceEnabled ? 3 : 6);
                _timer = new System.Threading.Timer(_ => Tick(), null, TimeSpan.FromSeconds(1), interval);
            }
        }
    }

    private void Tick()
    {
        if (Interlocked.Exchange(ref _ticking, 1) == 1)
            return;

        try
        {
            // Todo el estado interno se toca bajo el mismo candado que Apply/Dispose.
            lock (_gate)
            {
                var settings = _settings;
                ApplyRules(settings);

                if (settings.BalanceEnabled)
                    Balance(settings);
            }
        }
        catch (Exception ex)
        {
            ChangeLog.Error(LocalizationManager.T("Log.RulesError", ex.Message));
        }
        finally
        {
            Volatile.Write(ref _ticking, 0);
        }
    }

    // --------------------------------------------------------------- reglas fijas

    private void ApplyRules(ProcessSettings settings)
    {
        var rules = settings.Rules.Where(r => r.Enabled && r.Name.Length > 0)
            .GroupBy(r => ProcessControl.NormalizeName(r.Name), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Last(), StringComparer.OrdinalIgnoreCase);

        if (rules.Count == 0)
            return;

        var now = DateTime.UtcNow;
        var alive = new HashSet<int>();

        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                var name = ProcessControl.SafeName(process);
                if (name.Length == 0 || !rules.TryGetValue(name, out var rule))
                    continue;

                var pid = process.Id;
                alive.Add(pid);

                // Se reaplica cada minuto por si el propio programa cambia su prioridad o afinidad.
                if (_ruleApplied.TryGetValue(pid, out var last) && now - last < TimeSpan.FromMinutes(1))
                    continue;

                ApplyRule(pid, rule);
                _ruleApplied[pid] = now;
            }
        }

        foreach (var gone in _ruleApplied.Keys.Where(pid => !alive.Contains(pid)).ToList())
            _ruleApplied.Remove(gone);
    }

    /// <summary>Aplica una regla a un proceso concreto (también se usa desde el botón "Aplicar ahora").</summary>
    public static bool ApplyRule(int pid, ProcessRule rule)
    {
        var ok = true;

        if (Enum.TryParse<ProcessPriorityClass>(rule.Priority, out var priority))
            ok &= ProcessControl.TrySetPriority(pid, priority);

        if (rule.AffinityMask != 0)
            ok &= ProcessControl.TrySetAffinity(pid, rule.AffinityMask);

        if (rule.EfficiencyMode)
            ok &= ProcessControl.TrySetEfficiencyMode(pid, true);

        return ok;
    }

    // ---------------------------------------------------------------- equilibrio

    private void Balance(ProcessSettings settings)
    {
        var foreground = MemoryNative.GetForegroundProcessId();
        var threshold = Math.Clamp(settings.BalanceThresholdPercent, 5, 95);
        var ticksNeeded = Math.Max(1, (int)Math.Ceiling(Math.Max(3, settings.BalanceSeconds) / 3.0));
        var managed = settings.Rules.Where(r => r.Enabled).Select(r => ProcessControl.NormalizeName(r.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var samples = _sampler.Sample();
        var byPid = samples.ToDictionary(s => s.Pid);

        // Devolver la prioridad a quien se ha calmado, ha pasado a primer plano o ya no existe.
        foreach (var (pid, previous) in _lowered.ToList())
        {
            if (!byPid.TryGetValue(pid, out var info))
            {
                _lowered.Remove(pid);
                continue;
            }

            if (pid == foreground || info.CpuPercent < threshold / 2.0)
            {
                ProcessControl.TrySetPriority(pid, previous);
                _lowered.Remove(pid);
                _overCount.Remove(pid);
                Balanced?.Invoke(LocalizationManager.T("Log.BalanceRestored", info.Name));
            }
        }

        foreach (var sample in samples)
        {
            var pid = sample.Pid;
            if (pid <= 4 || pid == foreground || pid == Environment.ProcessId || _lowered.ContainsKey(pid)
                || Protected.Contains(sample.Name) || managed.Contains(sample.Name))
            {
                continue;
            }

            if (sample.CpuPercent < threshold)
            {
                _overCount.Remove(pid);
                continue;
            }

            // Los valores de ProcessPriorityClass no están ordenados: se listan los que NO se tocan.
            if (sample.Priority is null or ProcessPriorityClass.Idle or ProcessPriorityClass.BelowNormal)
                continue; // ya está por debajo de Normal o no se puede leer

            _overCount[pid] = _overCount.GetValueOrDefault(pid) + 1;
            if (_overCount[pid] < ticksNeeded)
                continue;

            if (ProcessControl.TrySetPriority(pid, ProcessPriorityClass.BelowNormal))
            {
                _lowered[pid] = sample.Priority ?? ProcessPriorityClass.Normal;
                Balanced?.Invoke(LocalizationManager.T("Log.BalanceLowered", sample.Name, sample.CpuPercent));
            }
        }

        foreach (var gone in _overCount.Keys.Where(pid => !byPid.ContainsKey(pid)).ToList())
            _overCount.Remove(gone);
    }

    /// <summary>Devuelve la prioridad original a todo lo que el equilibrio automático había bajado.</summary>
    private void RestoreBalanced()
    {
        foreach (var (pid, previous) in _lowered.ToList())
            ProcessControl.TrySetPriority(pid, previous);

        _lowered.Clear();
        _overCount.Clear();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = null;
            RestoreBalanced();
        }
    }
}
