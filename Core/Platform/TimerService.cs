using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;

namespace WinForge.Core.Platform;

/// <summary>
/// Mantiene la resolución del temporizador de Windows de forma FIABLE. La petición no la hace el proceso con ventana (WPF
/// la pisa mientras anima y al ocultar la ventana) sino un proceso auxiliar sin interfaz (<see cref="TimerWorker"/>) que se
/// cierra solo con la app. Todo lo que muestra la interfaz se lee de Windows (<see cref="GetHealth"/>), no de lo que la app
/// cree haber pedido; si la resolución se pierde, el vigilante (<see cref="Reassert"/>) la recupera y lo deja anotado.
/// </summary>
public static class TimerService
{
    private static readonly object Gate = new();

    private static Process? _holder;
    private static uint _units;            // lo pedido (0 = nada)
    private static int _status;            // NTSTATUS con el que Windows respondió a la petición
    private static bool _inProcess;        // plan B: no se pudo lanzar el auxiliar y se pide desde este proceso
    private static int _reasserts;
    private static DateTime? _lastLostUtc;
    private static long _lastWarningTicks;
    private static long _lastRestartTicks;
    private static volatile bool _suspended;

    public static event Action<string>? Warning;

    public static bool IsHolding => GetHealth().Holding;

    // ------------------------------------------------------------------ pedir

    /// <summary>Pide y mantiene una resolución (se limita al rango del hardware). Devuelve la que Windows usa ahora, en ms.</summary>
    public static double Hold(double milliseconds)
    {
        Start(TimerResolution.ToUnitsClamped(milliseconds));
        return TimerResolution.Query().CurrentMs;
    }

    /// <summary>Retira la petición (Windows vuelve a lo que pidan los demás programas).</summary>
    public static void Release()
    {
        Process? old;
        lock (Gate)
        {
            _units = 0;
            _status = 0;
            old = _holder;
            _holder = null;
            _inProcess = false;
        }

        Kill(old);
        TimerResolution.Release();
    }

    public static void Reapply()
    {
        uint units;
        lock (Gate)
            units = _units;

        if (units != 0)
            Start(units);
    }

    private static void Start(uint units)
    {
        lock (Gate)
        {
            var old = _holder;
            _lastRestartTicks = Environment.TickCount64;

            if (TrySpawnHolder(units, out var fresh, out var status))
            {
                // El nuevo ya está pidiendo cuando se retira el viejo: nunca hay un hueco sin petición.
                _holder = fresh;
                _units = units;
                _status = status;
                _inProcess = false;
                TimerResolution.Release();
            }
            else
            {
                // Plan B: sin el auxiliar la petición se hace desde este proceso (la interfaz puede pisarla, el vigilante la recupera).
                _holder = null;
                _units = units;
                _inProcess = true;
                TimerResolution.Hold(units / (double)TimerResolution.UnitsPerMillisecond);
                _status = TimerResolution.GetHealth().Status;
            }

            Kill(old);
        }
    }

    private static ProcessStartInfo WorkerInfo(params string[] arguments)
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Unknown executable path.");
        var info = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            WorkingDirectory = Path.GetDirectoryName(exe) ?? Environment.CurrentDirectory,
        };

        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);

        info.ArgumentList.Add(TimerWorker.ParentArgument);
        info.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        return info;
    }

    private static bool TrySpawnHolder(uint units, out Process? process, out int status)
    {
        process = null;
        status = 0;

        try
        {
            var started = Process.Start(WorkerInfo(TimerWorker.HolderArgument, units.ToString(CultureInfo.InvariantCulture)));
            if (started is null)
                return false;

            // El auxiliar contesta "OK <código>" en cuanto Windows acepta (o rechaza) la petición.
            var read = started.StandardOutput.ReadLineAsync();
            if (!read.Wait(8000) || read.Result is not { } line)
            {
                Kill(started);
                return false;
            }

            var parts = line.Split(' ');
            if (parts.Length != 2 || !int.TryParse(parts[1], out status))
            {
                Kill(started);
                return false;
            }

            if (parts[0] != "OK")
            {
                Kill(started);
                return false;
            }

            process = started;
            return true;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or AggregateException or IOException)
        {
            return false;
        }
    }

    private static void Kill(Process? process)
    {
        if (process is null)
            return;

        try
        {
            if (!process.HasExited)
                process.Kill();
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            // Ya había terminado.
        }
        finally
        {
            process.Dispose();
        }
    }

    // --------------------------------------------------------------- verificar

    /// <summary>Estado verificado: lo pedido contra lo que Windows está usando AHORA (leído del sistema, no de una variable).</summary>
    public static TimerHealth GetHealth()
    {
        uint units;
        int status, reasserts;
        bool alive;
        DateTime? lastLost;
        lock (Gate)
        {
            units = _units;
            status = _status;
            reasserts = _reasserts;
            lastLost = _lastLostUtc;
            alive = _inProcess ? TimerResolution.IsHolding : _holder is { HasExited: false };
        }

        var current = TimerResolution.RawQueryCurrent();
        var holding = units != 0 && alive && status >= 0;
        var inEffect = holding && current <= units + TimerResolution.Tolerance;
        return new TimerHealth(holding, units != 0 && status < 0, units / (double)TimerResolution.UnitsPerMillisecond,
            current / (double)TimerResolution.UnitsPerMillisecond, inEffect, status, reasserts, lastLost);
    }

    /// <summary>
    /// Vigilante (se llama cada pocos segundos; una consulta al sistema por vuelta): si el auxiliar murió o Windows usa algo
    /// más grueso de lo pedido, lo recupera y lo anota en el registro. Devuelve true si tuvo que actuar.
    /// </summary>
    public static bool Reassert()
    {
        if (_suspended)
            return false;

        uint units;
        int status;
        bool alive;
        lock (Gate)
        {
            units = _units;
            status = _status;
            alive = _inProcess ? TimerResolution.IsHolding : _holder is { HasExited: false };
        }

        if (units == 0)
            return false;

        var before = TimerResolution.RawQueryCurrent();
        var inEffect = alive && status >= 0 && before <= units + TimerResolution.Tolerance;
        if (inEffect)
            return false;

        if (_inProcess)
        {
            // Plan B: la pide de nuevo este proceso (rápido y sin lanzar nada).
            TimerResolution.Reapply();
        }
        else
        {
            // Con el auxiliar vivo y Windows aún así usando otra cosa, no se reinicia sin parar: como mucho una vez por minuto.
            var recentlyRestarted = Environment.TickCount64 - _lastRestartTicks < 60_000;
            if (alive && status >= 0 && recentlyRestarted)
                return false;

            Start(units);
        }

        var after = TimerResolution.RawQueryCurrent();
        lock (Gate)
        {
            _reasserts++;
            _lastLostUtc = DateTime.UtcNow;
        }

        // Aviso al registro de cambios, sin inundarlo (una vez cada 10 minutos como máximo).
        var now = Environment.TickCount64;
        if (_lastWarningTicks == 0 || now - _lastWarningTicks > 600_000)
        {
            _lastWarningTicks = now;
            var reason = alive ? "Windows was using a coarser resolution" : "the helper process was not running";
            Warning?.Invoke($"Timer resolution: {reason} ({before / (double)TimerResolution.UnitsPerMillisecond:0.0000} ms while {units / (double)TimerResolution.UnitsPerMillisecond:0.0000} ms was requested); re-applied (now {after / (double)TimerResolution.UnitsPerMillisecond:0.0000} ms).");
        }

        return true;
    }

    // --------------------------------------------------------------- auto-ajuste

    /// <summary>Auto-ajuste en un proceso auxiliar sin ventana (las animaciones de la interfaz no contaminan la medición).</summary>
    public static async Task<TuneResult> AutoTuneAsync(IProgress<double>? progress, CancellationToken ct)
    {
        uint previous;
        lock (Gate)
            previous = _units;

        _suspended = true;
        Release(); // el punto de partida de la medición es "sin ninguna petición"
        try
        {
            Process? worker;
            try
            {
                worker = Process.Start(WorkerInfo(TimerWorker.TuneArgument));
            }
            catch (Win32Exception)
            {
                worker = null;
            }

            if (worker is null)
                return await TimerResolution.AutoTuneAsync(progress, ct); // plan B: en este mismo proceso

            using (worker)
            using (ct.Register(() => { try { worker.Kill(); } catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { } }))
            {
                TuneResult? result = null;
                string? line;
                while ((line = await worker.StandardOutput.ReadLineAsync()) is not null)
                {
                    if (line.StartsWith("P ", StringComparison.Ordinal)
                        && double.TryParse(line.AsSpan(2), NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                    {
                        progress?.Report(value);
                    }
                    else if (line.StartsWith("R ", StringComparison.Ordinal))
                    {
                        result = JsonSerializer.Deserialize<TuneResult>(line[2..]);
                    }
                }

                ct.ThrowIfCancellationRequested();
                return result ?? throw new InvalidOperationException("The tuning process did not return a result.");
            }
        }
        finally
        {
            if (previous != 0)
                Start(previous);

            _suspended = false;
        }
    }
}
