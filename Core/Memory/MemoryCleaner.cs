using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace WinForge.Core.Memory;

/// <summary>Qué partes de la memoria se limpian. Se pueden combinar.</summary>
[Flags]
public enum CleanTargets
{
    None = 0,

    /// <summary>EmptyWorkingSet (psapi) sobre cada proceso accesible.</summary>
    WorkingSets = 1,

    /// <summary>Escribe a disco y libera la lista de páginas modificadas (MemoryFlushModifiedList).</summary>
    ModifiedPages = 2,

    /// <summary>Vacía toda la Standby List (MemoryPurgeStandbyList).</summary>
    StandbyList = 4,

    /// <summary>Vacía solo la Standby List de prioridades bajas (MemoryPurgeLowPriorityStandbyList).</summary>
    LowPriorityStandby = 8,

    /// <summary>Vacía la caché de archivos del sistema (SetSystemFileCacheSize).</summary>
    SystemFileCache = 16,

    /// <summary>Combinación recomendada: working sets → modificadas → standby (en ese orden).</summary>
    Standard = WorkingSets | ModifiedPages | StandbyList,

    All = Standard | SystemFileCache,
}

public enum CleanTrigger
{
    Manual,
    Periodic,
    Smart,
}

/// <summary>Foto del estado de la memoria física. Todos los valores en bytes.</summary>
public readonly record struct MemorySnapshot(
    ulong TotalBytes,
    ulong FreeBytes,
    ulong StandbyBytes,
    ulong ModifiedBytes,
    ulong AvailableBytes,
    bool StandbyKnown)
{
    /// <summary>Memoria en uso real: total − libre − standby (incluye las páginas modificadas).</summary>
    public ulong UsedBytes
    {
        get
        {
            var reclaimable = FreeBytes + StandbyBytes;
            return TotalBytes > reclaimable ? TotalBytes - reclaimable : 0;
        }
    }

    public double UsedPercent => Percent(UsedBytes);
    public double StandbyPercent => Percent(StandbyBytes);
    public double FreePercent => Percent(FreeBytes);
    public double ModifiedPercent => Percent(ModifiedBytes);

    private double Percent(ulong value) => TotalBytes == 0 ? 0 : value * 100.0 / TotalBytes;
}

/// <summary>Resultado de un paso concreto de la limpieza. ErrorCode: NTSTATUS (0 = éxito) o código Win32.</summary>
public sealed record CleanStep(CleanTargets Target, bool Success, int ErrorCode, string? Detail = null)
{
    public string ErrorCodeHex => $"0x{ErrorCode:X8}";
}

public sealed class CleanResult
{
    public required CleanTrigger Trigger { get; init; }
    public required CleanTargets Targets { get; init; }
    public required MemorySnapshot Before { get; init; }
    public required MemorySnapshot After { get; init; }
    public required TimeSpan Duration { get; init; }
    public required IReadOnlyList<CleanStep> Steps { get; init; }
    public required int ProcessesTrimmed { get; init; }
    public required int ProcessesSkipped { get; init; }
    public DateTime Timestamp { get; } = DateTime.Now;

    /// <summary>RAM libre ganada (Libre después − Libre antes). Nunca negativa.</summary>
    public ulong FreedBytes => After.FreeBytes > Before.FreeBytes ? After.FreeBytes - Before.FreeBytes : 0;

    public bool Success => Steps.Count > 0 && Steps.All(s => s.Success);
    public bool PartialSuccess => Steps.Any(s => s.Success);
}

/// <summary>Umbrales de la limpieza inteligente.</summary>
public sealed class SmartCleanSettings
{
    /// <summary>Limpia si la Standby List supera este tamaño. Por defecto 4 GB.</summary>
    public ulong StandbyThresholdBytes { get; set; } = 4UL * 1024 * 1024 * 1024;

    /// <summary>Limpia si la RAM libre (Free + Zero) cae por debajo de este porcentaje. Por defecto 15 %.</summary>
    public double MinFreePercent { get; set; } = 15;

    /// <summary>
    /// Para la regla de RAM libre: solo se limpia si hay al menos esta cantidad de Standby que recuperar.
    /// Evita bucles inútiles cuando la memoria está realmente ocupada por procesos (limpiar no ayudaría).
    /// </summary>
    public ulong MinReclaimableStandbyBytes { get; set; } = 512UL * 1024 * 1024;

    public TimeSpan CheckInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Tiempo mínimo entre dos limpiezas inteligentes consecutivas.</summary>
    public TimeSpan Cooldown { get; set; } = TimeSpan.FromSeconds(60);

    public CleanTargets Targets { get; set; } = CleanTargets.Standard;
}

/// <summary>
/// Motor de limpieza de memoria de bajo nivel. Requiere ejecutarse elevado (Administrador).
/// Los eventos <see cref="Cleaned"/> y <see cref="Faulted"/> se disparan en un hilo de fondo:
/// hay que pasar a Dispatcher.Invoke antes de tocar la UI.
/// </summary>
public sealed class MemoryCleaner : IDisposable
{
    private static readonly Lazy<PrivilegeReport> Privileges = new(EnablePrivileges, LazyThreadSafetyMode.ExecutionAndPublication);

    private readonly SemaphoreSlim _cleanLock = new(1, 1);
    private readonly object _loopGate = new();

    private CancellationTokenSource? _periodicCts;
    private CancellationTokenSource? _smartCts;
    private DateTime _lastSmartClean = DateTime.MinValue;
    private HashSet<string> _excluded = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    /// <summary>Si es true (por defecto) no se vacía el working set de la app en primer plano: en un juego provocaría tirones.</summary>
    public bool SkipForegroundProcess { get; set; } = true;

    public bool IsPeriodicRunning { get { lock (_loopGate) return _periodicCts is not null; } }
    public bool IsSmartRunning { get { lock (_loopGate) return _smartCts is not null; } }

    public event Action<CleanResult>? Cleaned;
    public event Action<Exception>? Faulted;

    // ------------------------------------------------------------ estado

    /// <summary>Privilegios que se pudieron habilitar. Si falta alguno, esa parte de la limpieza fallará.</summary>
    public static PrivilegeReport PrivilegeStatus => Privileges.Value;

    /// <summary>Estado actual de la memoria física. Barata de llamar (se puede sondear cada segundo).</summary>
    public static MemorySnapshot GetSnapshot()
    {
        _ = Privileges.Value;

        var status = new MemoryNative.MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryNative.MemoryStatusEx>() };
        if (!MemoryNative.GlobalMemoryStatusEx(ref status))
            throw new Win32Exception(Marshal.GetLastWin32Error());

        var total = status.TotalPhys;
        var available = status.AvailPhys;

        if (!TryQueryMemoryLists(out var lists))
            return new MemorySnapshot(total, available, 0, 0, available, StandbyKnown: false);

        var page = (ulong)Environment.SystemPageSize;
        var free = Math.Min(total, (lists.Zero + lists.Free) * page);
        var standby = Math.Min(total - free, lists.Standby * page);
        var modified = Math.Min(total, (lists.Modified + lists.ModifiedNoWrite) * page);

        return new MemorySnapshot(total, free, standby, modified, available, StandbyKnown: true);
    }

    /// <summary>Procesos que nunca se tocan (se compara sin distinguir mayúsculas y sin ".exe").</summary>
    public void SetExcludedProcesses(IEnumerable<string> processNames)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in processNames)
        {
            var clean = name.Trim();
            if (clean.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                clean = clean[..^4];
            if (clean.Length > 0)
                set.Add(clean);
        }

        Volatile.Write(ref _excluded, set);
    }

    // ----------------------------------------------------------- manual

    /// <summary>
    /// Limpieza inmediata. Las limpiezas se ejecutan de una en una; si ya hay una en curso,
    /// con <paramref name="waitIfBusy"/> = false devuelve null en vez de esperar.
    /// </summary>
    public async Task<CleanResult?> CleanAsync(
        CleanTargets targets = CleanTargets.Standard,
        CleanTrigger trigger = CleanTrigger.Manual,
        bool waitIfBusy = true,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (targets == CleanTargets.None)
            throw new ArgumentException("Se necesita al menos un objetivo de limpieza.", nameof(targets));

        if (waitIfBusy)
            await _cleanLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        else if (!await _cleanLock.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            return null;

        try
        {
            var result = await Task.Run(() => CleanCore(targets, trigger, cancellationToken), cancellationToken).ConfigureAwait(false);
            Cleaned?.Invoke(result);
            return result;
        }
        finally
        {
            _cleanLock.Release();
        }
    }

    // --------------------------------------------------------- periódica

    /// <summary>Limpia cada <paramref name="interval"/> en segundo plano (mínimo 10 s). Reemplaza cualquier modo periódico previo.</summary>
    public void StartPeriodic(TimeSpan interval, CleanTargets targets = CleanTargets.Standard)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfLessThan(interval, TimeSpan.FromSeconds(10));

        var cts = new CancellationTokenSource();
        lock (_loopGate)
        {
            StopLoop(ref _periodicCts);
            _periodicCts = cts;
        }

        _ = RunLoopAsync(interval,
            ct => CleanAsync(targets, CleanTrigger.Periodic, waitIfBusy: false, ct),
            cts.Token);
    }

    public void StopPeriodic()
    {
        lock (_loopGate)
            StopLoop(ref _periodicCts);
    }

    // ------------------------------------------------------- inteligente

    /// <summary>Evalúa cada <see cref="SmartCleanSettings.CheckInterval"/> si se superan los umbrales y solo entonces limpia.</summary>
    public void StartSmart(SmartCleanSettings settings)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentOutOfRangeException.ThrowIfLessThan(settings.CheckInterval, TimeSpan.FromSeconds(1));

        var cts = new CancellationTokenSource();
        lock (_loopGate)
        {
            StopLoop(ref _smartCts);
            _smartCts = cts;
        }

        _ = RunLoopAsync(settings.CheckInterval, async ct =>
        {
            if (DateTime.UtcNow - _lastSmartClean < settings.Cooldown)
                return;

            if (!ShouldClean(GetSnapshot(), settings))
                return;

            var result = await CleanAsync(settings.Targets, CleanTrigger.Smart, waitIfBusy: false, ct).ConfigureAwait(false);
            if (result is not null)
                _lastSmartClean = DateTime.UtcNow;
        }, cts.Token);
    }

    public void StopSmart()
    {
        lock (_loopGate)
            StopLoop(ref _smartCts);
    }

    /// <summary>
    /// Regla de la limpieza inteligente (pública para poder mostrarla/probarla desde la UI):
    ///  1) Standby mayor que el umbral, o
    ///  2) RAM libre por debajo del mínimo y con suficiente Standby recuperable.
    /// </summary>
    public static bool ShouldClean(MemorySnapshot snapshot, SmartCleanSettings settings)
    {
        if (!snapshot.StandbyKnown)
            return false;

        if (snapshot.StandbyBytes >= settings.StandbyThresholdBytes)
            return true;

        return snapshot.FreePercent < settings.MinFreePercent
               && snapshot.StandbyBytes >= settings.MinReclaimableStandbyBytes;
    }

    // ----------------------------------------------------------- núcleo

    private CleanResult CleanCore(CleanTargets targets, CleanTrigger trigger, CancellationToken ct)
    {
        _ = Privileges.Value;

        var stopwatch = Stopwatch.StartNew();
        var before = GetSnapshot();
        var steps = new List<CleanStep>();
        int trimmed = 0, skipped = 0;

        // El orden importa: al vaciar los working sets las páginas pasan a Modified/Standby,
        // así que primero se recortan procesos, luego se escriben las modificadas y por último se vacía Standby.
        if (targets.HasFlag(CleanTargets.WorkingSets))
        {
            (trimmed, skipped) = TrimWorkingSets(ct);
            // Código 5 = ERROR_ACCESS_DENIED: no se pudo recortar ningún proceso (típico sin elevación).
            steps.Add(new CleanStep(CleanTargets.WorkingSets, trimmed > 0, trimmed > 0 ? 0 : 5,
                $"{trimmed} trimmed, {skipped} skipped"));
        }

        ct.ThrowIfCancellationRequested();

        if (targets.HasFlag(CleanTargets.ModifiedPages))
            steps.Add(RunMemoryListCommand(CleanTargets.ModifiedPages, MemoryListCommand.FlushModifiedList));

        ct.ThrowIfCancellationRequested();

        if (targets.HasFlag(CleanTargets.StandbyList))
            steps.Add(RunMemoryListCommand(CleanTargets.StandbyList, MemoryListCommand.PurgeStandbyList));
        else if (targets.HasFlag(CleanTargets.LowPriorityStandby))
            steps.Add(RunMemoryListCommand(CleanTargets.LowPriorityStandby, MemoryListCommand.PurgeLowPriorityStandbyList));

        ct.ThrowIfCancellationRequested();

        if (targets.HasFlag(CleanTargets.SystemFileCache))
        {
            var ok = MemoryNative.SetSystemFileCacheSize(new IntPtr(-1), new IntPtr(-1), 0);
            steps.Add(new CleanStep(CleanTargets.SystemFileCache, ok, ok ? 0 : Marshal.GetLastWin32Error()));
        }

        stopwatch.Stop();

        return new CleanResult
        {
            Trigger = trigger,
            Targets = targets,
            Before = before,
            After = GetSnapshot(),
            Duration = stopwatch.Elapsed,
            Steps = steps,
            ProcessesTrimmed = trimmed,
            ProcessesSkipped = skipped,
        };
    }

    private static CleanStep RunMemoryListCommand(CleanTargets target, MemoryListCommand command)
    {
        var value = (int)command;
        var status = MemoryNative.NtSetSystemInformation(MemoryNative.SystemMemoryListInformation, ref value, sizeof(int));

        // NTSTATUS: >= 0 es éxito. 0xC0000061 = el token no tiene SeProfileSingleProcessPrivilege (no se ejecuta como admin).
        var detail = status == MemoryNative.StatusPrivilegeNotHeld ? "STATUS_PRIVILEGE_NOT_HELD" : null;
        return new CleanStep(target, status >= 0, status, detail);
    }

    private (int Trimmed, int Skipped) TrimWorkingSets(CancellationToken ct)
    {
        var excluded = Volatile.Read(ref _excluded);
        var foreground = SkipForegroundProcess ? MemoryNative.GetForegroundProcessId() : 0;
        int trimmed = 0, skipped = 0;

        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                ct.ThrowIfCancellationRequested();

                int pid;
                string name;
                try
                {
                    pid = process.Id;
                    name = process.ProcessName;
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
                {
                    skipped++; // terminó mientras se enumeraba
                    continue;
                }

                // PID 0/4 = Idle/System. "Memory Compression" guarda memoria comprimida: recortarla es contraproducente.
                if (pid <= 4 || pid == foreground || excluded.Contains(name)
                    || name.Equals("Memory Compression", StringComparison.OrdinalIgnoreCase))
                {
                    skipped++;
                    continue;
                }

                var handle = MemoryNative.OpenProcess(MemoryNative.ProcessQueryInformation | MemoryNative.ProcessSetQuota, false, pid);
                if (handle == IntPtr.Zero)
                {
                    skipped++; // protegido (PPL, antivirus, anti-cheat) o ya cerrado
                    continue;
                }

                try
                {
                    if (MemoryNative.EmptyWorkingSet(handle))
                        trimmed++;
                    else
                        skipped++;
                }
                finally
                {
                    MemoryNative.CloseHandle(handle);
                }
            }
        }

        return (trimmed, skipped);
    }

    // ------------------------------------------------------------ bucles

    private async Task RunLoopAsync(TimeSpan interval, Func<CancellationToken, Task> tick, CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(interval);
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    await tick(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    Faulted?.Invoke(ex); // un fallo puntual no mata el bucle
                }
            }
        }
        catch (OperationCanceledException)
        {
            // parada normal
        }
    }

    private static void StopLoop(ref CancellationTokenSource? cts)
    {
        var current = cts;
        cts = null;
        if (current is null)
            return;

        current.Cancel();
        current.Dispose();
    }

    // --------------------------------------------------------- privilegios

    private static PrivilegeReport EnablePrivileges() => new(
        ProfileSingleProcess: MemoryNative.EnablePrivilege(MemoryNative.SeProfileSingleProcessPrivilege),
        IncreaseQuota: MemoryNative.EnablePrivilege(MemoryNative.SeIncreaseQuotaPrivilege),
        Debug: MemoryNative.EnablePrivilege(MemoryNative.SeDebugPrivilege));

    // ------------------------------------------------- lectura de listas NT

    private readonly record struct MemoryLists(ulong Zero, ulong Free, ulong Modified, ulong ModifiedNoWrite, ulong Standby);

    /// <summary>
    /// NtQuerySystemInformation(SystemMemoryListInformation) → SYSTEM_MEMORY_LIST_INFORMATION:
    /// 5 contadores (Zero, Free, Modified, ModifiedNoWrite, Bad), PageCountByPriority[8] (= Standby por prioridad),
    /// RepurposedPagesByPriority[8] y ModifiedPageCountPageFile. Todos SIZE_T, medidos en páginas.
    /// </summary>
    private static bool TryQueryMemoryLists(out MemoryLists lists)
    {
        const int minimumFields = 22;
        var size = minimumFields * sizeof(long);

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                var status = MemoryNative.NtQuerySystemInformation(MemoryNative.SystemMemoryListInformation, buffer, size, out var needed);

                if (status >= 0)
                {
                    ulong Field(int index) => (ulong)Marshal.ReadInt64(buffer, index * sizeof(long));

                    ulong standby = 0;
                    for (var priority = 0; priority < 8; priority++)
                        standby += Field(5 + priority);

                    lists = new MemoryLists(Field(0), Field(1), Field(2), Field(3), standby);
                    return true;
                }

                if (status == MemoryNative.StatusInfoLengthMismatch && needed > size)
                {
                    size = needed;
                    continue;
                }

                break;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        lists = default;
        return false;
    }

    // ----------------------------------------------------------- limpieza

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        lock (_loopGate)
        {
            StopLoop(ref _periodicCts);
            StopLoop(ref _smartCts);
        }

        _cleanLock.Dispose();
    }
}

/// <summary>Resultado de habilitar los privilegios del token. false = esa operación fallará.</summary>
public readonly record struct PrivilegeReport(bool ProfileSingleProcess, bool IncreaseQuota, bool Debug)
{
    /// <summary>true cuando el proceso está elevado y todos los privilegios se habilitaron.</summary>
    public bool AllGranted => ProfileSingleProcess && IncreaseQuota && Debug;
}

public static class ByteFormat
{
    /// <summary>1536 MB → "1.50 GB" (usa la cultura de UI actual para el separador decimal).</summary>
    public static string Format(ulong bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return string.Create(CultureInfo.CurrentUICulture, $"{value:0.##} {units[unit]}");
    }
}
