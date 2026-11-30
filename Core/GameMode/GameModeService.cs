using System.Diagnostics;
using System.IO;
using System.Text.Json;
using WinForge.Core.Common;
using WinForge.Core.Memory;
using WinForge.Core.Platform;
using WinForge.Localization;
using WinForge.Services;

namespace WinForge.Core.GameMode;

/// <summary>
/// Modo Juego automático. Cada pocos segundos busca si se está ejecutando alguno de los juegos de la lista; mientras
/// dura, sube la prioridad del juego, reduce (o congela) los programas de fondo, limpia la RAM, mantiene el temporizador
/// y cambia al plan de energía de máximo rendimiento. Al cerrarse el juego devuelve TODO a como estaba.
/// </summary>
public sealed class GameModeService : IDisposable
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(4);

    private readonly RamAutomationService _ram;
    private readonly object _gate = new();
    private readonly object _state = new();
    private readonly Dictionary<int, ProcessPriorityClass> _reduced = new();
    private readonly HashSet<int> _suspended = new();

    private System.Threading.Timer? _timer;
    private GameModeSettings _settings = new();
    private int _ticking;

    private int _gamePid;
    private ProcessPriorityClass? _gamePreviousPriority;
    private bool _startedTimer;
    private string? _previousPlan;
    private int? _gamePreviousIo;
    private int _audioPid;
    private ProcessPriorityClass? _audioPreviousPriority;

    public GameModeService(RamAutomationService ram)
    {
        _ram = ram;
    }

    /// <summary>Cambia el estado (activo/inactivo, juego detectado). Se dispara en un hilo de fondo.</summary>
    public event Action? StateChanged;

    public bool IsActive { get; private set; }
    public string? ActiveGame { get; private set; }

    private static string SuspendedFile => Path.Combine(SettingsService.DataDirectory, "gamemode-suspended.json");

    /// <summary>Aplica la configuración: arranca o detiene la vigilancia de juegos.</summary>
    public void Apply(GameModeSettings settings)
    {
        lock (_gate)
        {
            _settings = settings;

            _timer?.Dispose();
            _timer = null;

            if (settings.Enabled)
                _timer = new System.Threading.Timer(_ => Tick(), null, TimeSpan.FromSeconds(1), PollInterval);
        }

        if (!settings.Enabled)
            Deactivate();
    }

    /// <summary>Reanuda procesos que quedaron congelados si WinForge se cerró de golpe durante una partida anterior.</summary>
    public void RecoverSuspended()
    {
        // Si la app se cerró a mitad de una partida con las notificaciones silenciadas o servicios parados, se devuelven ahora.
        ToastSilencer.Restore();
        ServicePauser.Resume();

        try
        {
            if (!File.Exists(SuspendedFile))
                return;

            var saved = JsonSerializer.Deserialize<List<SuspendedProcess>>(File.ReadAllText(SuspendedFile)) ?? new();
            foreach (var item in saved)
            {
                try
                {
                    using var process = Process.GetProcessById(item.Pid);
                    // El PID se reutiliza: solo se reanuda si es el mismo proceso (misma hora de inicio).
                    if (process.StartTime.Ticks == item.StartTicks)
                        ProcessControl.TryResume(item.Pid);
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // Ya no existe.
                }
            }

            File.Delete(SuspendedFile);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            ChangeLog.Warning(ex.Message);
        }
    }

    // ----------------------------------------------------------------- vigilancia

    private void Tick()
    {
        // Evita solapes si una pasada tarda más que el intervalo.
        if (Interlocked.Exchange(ref _ticking, 1) == 1)
            return;

        try
        {
            GameModeSettings settings;
            lock (_gate)
                settings = _settings;

            if (!settings.Enabled)
                return;

            var games = new HashSet<string>(settings.Games.Select(ProcessControl.NormalizeName), StringComparer.OrdinalIgnoreCase);
            var running = games.Count == 0 ? null : FindRunningGame(games);

            lock (_state)
            {
                if (running is not null && !IsActive)
                    Activate(settings, running.Value.Pid, running.Value.Name);
                else if (running is null && IsActive)
                    Deactivate();
                else if (running is not null && IsActive)
                {
                    ApplyToBackground(settings); // programas de fondo que hayan arrancado durante la partida
                    CountPlaytime(settings);
                }
            }
        }
        catch (Exception ex)
        {
            ChangeLog.Error(LocalizationManager.T("Log.GameModeError", ex.Message));
        }
        finally
        {
            Volatile.Write(ref _ticking, 0);
        }
    }

    private static (int Pid, string Name)? FindRunningGame(HashSet<string> names)
    {
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                var name = ProcessControl.SafeName(process);
                if (name.Length > 0 && names.Contains(name))
                    return (process.Id, name);
            }
        }

        return null;
    }

    // ------------------------------------------------------------------ activar

    private DateTime _lastCount;
    private DateTime _lastSaved;

    /// <summary>Suma el tiempo transcurrido al total jugado del juego activo (se guarda en disco como mucho una vez por minuto).</summary>
    private void CountPlaytime(GameModeSettings settings)
    {
        if (ActiveGame is not { } game)
            return;

        var now = DateTime.Now;
        var elapsed = (now - _lastCount).TotalSeconds;
        _lastCount = now;
        if (elapsed <= 0 || elapsed > 60)
            return;

        var entry = Playtime(settings, game);
        entry.Seconds += elapsed;
        entry.LastPlayed = now;

        if ((now - _lastSaved).TotalSeconds >= 60)
        {
            _lastSaved = now;
            SettingsService.Save();
        }
    }

    private static GamePlaytime Playtime(GameModeSettings settings, string game)
    {
        var existing = settings.Playtime.FirstOrDefault(p => p.Key.Equals(game, StringComparison.OrdinalIgnoreCase));
        if (existing.Value is not null)
            return existing.Value;

        var created = new GamePlaytime();
        settings.Playtime[game] = created;
        return created;
    }

    /// <summary>Anota la ruta del .exe del juego (sirve para sus ajustes de gráfica y pantalla completa).</summary>
    private static void LearnPath(GameModeSettings settings, int pid, string name)
    {
        if (settings.GamePaths.Keys.Any(k => k.Equals(name, StringComparison.OrdinalIgnoreCase)))
            return;

        try
        {
            using var process = Process.GetProcessById(pid);
            if (process.MainModule?.FileName is { Length: > 0 } path)
            {
                settings.GamePaths[name] = path;
                SettingsService.Save();
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // Proceso protegido o ya cerrado: no se aprende la ruta.
        }
    }

    private void Activate(GameModeSettings settings, int pid, string name)
    {
        _lastCount = DateTime.Now;
        _lastSaved = DateTime.Now;
        Playtime(settings, name).Sessions++;
        LearnPath(settings, pid, name);

        if (settings.SilenceNotifications)
            ToastSilencer.Silence();

        _gamePid = pid;
        _gamePreviousPriority = ProcessControl.GetPriority(pid);
        IsActive = true;
        ActiveGame = name;

        if (settings.RaisePriority)
        {
            ProcessControl.TrySetPriority(pid, ProcessPriorityClass.High);

            // También la prioridad de disco: el juego lee sus archivos antes que lo demás.
            _gamePreviousIo = IoPriority.Get(pid);
            if (_gamePreviousIo is not null && !IoPriority.TrySet(pid, 3))
                _gamePreviousIo = null;
        }

        if (settings.PrioritizeAudio)
            RaiseAudioPriority();

        if (settings.PauseServices)
        {
            var stopped = ServicePauser.Pause();
            if (stopped.Count > 0)
                ChangeLog.Info(LocalizationManager.T("Log.GameModeServices", string.Join(", ", stopped)));
        }

        ApplyToBackground(settings);

        if (settings.HoldTimer && !TimerService.IsHolding)
        {
            var configured = SettingsService.Current.Timer.TargetMs;
            TimerService.Hold(configured > 0 ? configured : TimerResolution.Query().FinestMs);
            _startedTimer = true;
        }

        if (settings.MaxPowerPlan)
        {
            try
            {
                // Siempre VGC MAX (se crea y verifica si falta): ningún otro plan de "máximo rendimiento".
                var previous = PowerPlans.SwitchToVgcMax();
                if (previous is not null)
                    _previousPlan = previous;
            }
            catch (InvalidOperationException ex)
            {
                ChangeLog.Warning(ex.Message);
            }
        }

        if (settings.CleanRam)
            _ = _ram.Cleaner.CleanAsync(CleanTargets.Standard, CleanTrigger.Manual, waitIfBusy: false);

        ChangeLog.Info(LocalizationManager.T("Log.GameModeOn", name, _reduced.Count, _suspended.Count));
        StateChanged?.Invoke();
    }

    /// <summary>El motor de audio de Windows (audiodg) pasa a prioridad alta mientras dura la partida.</summary>
    private void RaiseAudioPriority()
    {
        foreach (var process in Process.GetProcessesByName("audiodg"))
        {
            using (process)
            {
                _audioPid = process.Id;
                _audioPreviousPriority = ProcessControl.GetPriority(process.Id);
                if (_audioPreviousPriority is null || !ProcessControl.TrySetPriority(process.Id, ProcessPriorityClass.High))
                    _audioPreviousPriority = null;

                return;
            }
        }
    }

    /// <summary>Reduce o congela los programas configurados. Es idempotente: solo toca los PID que aún no ha tocado.</summary>
    private void ApplyToBackground(GameModeSettings settings)
    {
        if (!settings.ReduceBackground && !settings.PauseBackground)
            return;

        var reduce = new HashSet<string>(settings.ReduceBackground ? settings.ReduceList.Select(ProcessControl.NormalizeName) : Array.Empty<string>(),
            StringComparer.OrdinalIgnoreCase);
        var pause = new HashSet<string>(settings.PauseBackground ? settings.PauseList.Select(ProcessControl.NormalizeName) : Array.Empty<string>(),
            StringComparer.OrdinalIgnoreCase);

        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                var name = ProcessControl.SafeName(process);
                if (name.Length == 0 || process.Id == _gamePid || process.Id == Environment.ProcessId)
                    continue;

                if (pause.Contains(name) && !_suspended.Contains(process.Id))
                {
                    if (ProcessControl.TrySuspend(process.Id))
                    {
                        _suspended.Add(process.Id);
                        PersistSuspended();
                    }
                }
                else if (reduce.Contains(name) && !_reduced.ContainsKey(process.Id))
                {
                    var previous = ProcessControl.GetPriority(process.Id) ?? ProcessPriorityClass.Normal;
                    if (ProcessControl.TrySetPriority(process.Id, ProcessPriorityClass.BelowNormal))
                    {
                        ProcessControl.TrySetEfficiencyMode(process.Id, true);
                        _reduced[process.Id] = previous;
                    }
                }
            }
        }
    }

    // ---------------------------------------------------------------- desactivar

    /// <summary>Devuelve todo a su estado anterior. Seguro de llamar varias veces o con el modo ya inactivo.</summary>
    public void Deactivate()
    {
        lock (_state)
            DeactivateLocked();
    }

    private void DeactivateLocked()
    {
        if (!IsActive)
            return;

        var game = ActiveGame;
        ToastSilencer.Restore();
        SettingsService.Save();

        if (_gamePreviousPriority is { } previous && _gamePid != 0)
            ProcessControl.TrySetPriority(_gamePid, previous);

        if (_gamePreviousIo is { } previousIo && _gamePid != 0)
            IoPriority.TrySet(_gamePid, previousIo);

        if (_audioPreviousPriority is { } audioPrevious && _audioPid != 0)
            ProcessControl.TrySetPriority(_audioPid, audioPrevious);

        ServicePauser.Resume();
        _gamePreviousIo = null;
        _audioPreviousPriority = null;
        _audioPid = 0;

        foreach (var (pid, priority) in _reduced)
        {
            ProcessControl.TrySetPriority(pid, priority);
            ProcessControl.TrySetEfficiencyMode(pid, false);
        }

        foreach (var pid in _suspended)
            ProcessControl.TryResume(pid);

        _reduced.Clear();
        _suspended.Clear();
        PersistSuspended();

        if (_startedTimer && !SettingsService.Current.Timer.Enabled)
            TimerService.Release();

        _startedTimer = false;

        if (_previousPlan is not null)
        {
            PowerPlans.SetActive(_previousPlan);
            _previousPlan = null;
        }

        _gamePid = 0;
        _gamePreviousPriority = null;
        IsActive = false;
        ActiveGame = null;

        ChangeLog.Info(LocalizationManager.T("Log.GameModeOff", game ?? string.Empty));
        StateChanged?.Invoke();
    }

    // -------------------------------------------------------------- recuperación

    private sealed record SuspendedProcess(int Pid, long StartTicks);

    private void PersistSuspended()
    {
        try
        {
            if (_suspended.Count == 0)
            {
                if (File.Exists(SuspendedFile))
                    File.Delete(SuspendedFile);

                return;
            }

            var list = new List<SuspendedProcess>();
            foreach (var pid in _suspended)
            {
                try
                {
                    using var process = Process.GetProcessById(pid);
                    list.Add(new SuspendedProcess(pid, process.StartTime.Ticks));
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // Ya no existe.
                }
            }

            Directory.CreateDirectory(SettingsService.DataDirectory);
            File.WriteAllText(SuspendedFile, JsonSerializer.Serialize(list));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Sin registro de recuperación: no es crítico.
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = null;
        }

        Deactivate();
    }
}
