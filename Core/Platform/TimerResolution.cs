using System.Diagnostics;
using System.Runtime.InteropServices;

namespace WinForge.Core.Platform;

/// <summary>Resoluciones del temporizador del sistema en milisegundos.</summary>
/// <param name="CoarsestMs">La más gruesa (por defecto de Windows, ~15,6 ms).</param>
/// <param name="FinestMs">La más fina que admite el hardware (normalmente 0,5 ms).</param>
/// <param name="CurrentMs">La que está activa ahora mismo en todo el sistema (la mejor de todas las peticiones).</param>
public readonly record struct TimerInfo(double CoarsestMs, double FinestMs, double CurrentMs);

/// <summary>
/// Estadística de Thread.Sleep(1). El "delta" es lo que se pasa cada espera de 1 ms:
/// cuanto más cerca de 0, más preciso es el temporizador.
/// </summary>
public sealed record SleepStats(int Samples, double AvgDeltaMs, double TrimmedMeanMs, double MinDeltaMs, double MaxDeltaMs, double P99DeltaMs, double StdDevMs);

/// <param name="Holding">Windows aceptó la petición de este proceso.</param>
/// <param name="Rejected">Se pidió pero Windows la rechazó (<paramref name="Status"/> es el código).</param>
/// <param name="SystemMs">La resolución que el sistema está usando AHORA (leída de Windows).</param>
/// <param name="InEffect">Lo pedido está realmente en vigor (el sistema usa esa resolución o una más fina).</param>
/// <param name="Reasserts">Veces que hubo que reaplicarla porque el sistema se había salido de ella.</param>
public sealed record TimerHealth(bool Holding, bool Rejected, double HeldMs, double SystemMs, bool InEffect, int Status, int Reasserts, DateTime? LastLostUtc);

public sealed record TuneResult(double BestMs, SleepStats Baseline, SleepStats Tuned, int CandidatesTested);

/// <summary>
/// Control real del temporizador de Windows (ntdll!NtSetTimerResolution) y medición del delta de Sleep(1).
/// Mantener la petición solo funciona mientras este proceso siga vivo.
/// </summary>
public static class TimerResolution
{
    private const long UnitsPerMs = 10_000; // Windows mide la resolución en unidades de 100 ns

    [DllImport("ntdll.dll")]
    private static extern int NtQueryTimerResolution(out uint minimumResolution, out uint maximumResolution, out uint currentResolution);

    [DllImport("ntdll.dll")]
    private static extern int NtSetTimerResolution(uint desiredResolution, [MarshalAs(UnmanagedType.U1)] bool setResolution, out uint currentResolution);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessInformation(IntPtr process, int informationClass, ref ProcessPowerThrottlingState info, int size);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessPowerThrottlingState
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    private const int ProcessPowerThrottling = 4;
    private const uint PowerThrottlingCurrentVersion = 1;
    private const uint PowerThrottlingExecutionSpeed = 0x1;
    private const uint PowerThrottlingIgnoreTimerResolution = 0x4;

    private static readonly object Gate = new();
    private static uint _heldUnits;
    private static uint _requestedUnits;   // lo que se pidió la última vez (aunque Windows lo haya rechazado)
    private static int _lastStatus;        // NTSTATUS de la última petición: 0 = aceptada
    private static int _reasserts;
    private static DateTime? _lastLostUtc;
    private static long _lastWarningTicks;

    /// <summary>Se avisa (como mucho cada 10 min) cuando el sistema se salió de la resolución pedida y hubo que reaplicarla.</summary>
    public static event Action<string>? Warning;

    public static bool IsHolding
    {
        get { lock (Gate) return _heldUnits != 0; }
    }

    /// <summary>Resolución que este proceso mantiene (ms); 0 si no mantiene ninguna.</summary>
    public static double HeldMs
    {
        get { lock (Gate) return _heldUnits / (double)UnitsPerMs; }
    }

    public static TimerInfo Query()
    {
        NtQueryTimerResolution(out var coarsest, out var finest, out var current);
        return new TimerInfo(coarsest / (double)UnitsPerMs, finest / (double)UnitsPerMs, current / (double)UnitsPerMs);
    }

    /// <summary>
    /// Windows 11 deja de respetar la petición de temporizador de un proceso cuya ventana está minimizada, oculta o tapada,
    /// y además lo marca como "eficiente" (EcoQoS). Esta llamada excluye a ESTE proceso de ambos comportamientos para que
    /// la resolución siga activa en segundo plano. Falla sin efecto en versiones anteriores a Windows 11 / 10 2004.
    /// </summary>
    public static bool OptOutOfTimerThrottling()
    {
        var state = new ProcessPowerThrottlingState
        {
            Version = PowerThrottlingCurrentVersion,
            ControlMask = PowerThrottlingExecutionSpeed | PowerThrottlingIgnoreTimerResolution,
            StateMask = 0, // máscara de control activa + estado 0 = "no limitar" de forma explícita
        };

        return SetProcessInformation(GetCurrentProcess(), ProcessPowerThrottling, ref state, Marshal.SizeOf<ProcessPowerThrottlingState>());
    }

    /// <summary>Pide y mantiene una resolución (se limita al rango del hardware). Devuelve la resolución global resultante en ms.</summary>
    public static double Hold(double milliseconds)
    {
        var info = Query();
        var units = ToUnits(Math.Clamp(milliseconds, info.FinestMs, info.CoarsestMs));
        return HoldUnits(units);
    }

    /// <summary>Pide y mantiene la resolución más fina disponible.</summary>
    public static double HoldFinest() => Hold(Query().FinestMs);

    private static double HoldUnits(uint units)
    {
        lock (Gate)
        {
            var status = NtSetTimerResolution(units, true, out var current);
            _requestedUnits = units;
            _lastStatus = status;

            // Solo se da por "mantenida" si Windows aceptó la petición: así la interfaz nunca afirma algo que no es cierto.
            _heldUnits = status >= 0 ? units : 0;
            return current / (double)UnitsPerMs;
        }
    }

    /// <summary>Estado verificado: lo pedido contra lo que Windows está usando AHORA (leído del sistema, no de una variable).</summary>
    public static TimerHealth GetHealth()
    {
        uint held, requested;
        int status, reasserts;
        DateTime? lastLost;
        lock (Gate)
        {
            held = _heldUnits;
            requested = _requestedUnits;
            status = _lastStatus;
            reasserts = _reasserts;
            lastLost = _lastLostUtc;
        }

        NtQueryTimerResolution(out _, out _, out var current);
        var heldMs = held / (double)UnitsPerMs;
        var systemMs = current / (double)UnitsPerMs;
        return new TimerHealth(held != 0, requested != 0 && held == 0, heldMs, systemMs, held != 0 && current <= held + Tolerance, status, reasserts, lastLost);
    }

    /// <summary>Vuelve a pedir la resolución ya (botón "Reaplicar" y comprobaciones periódicas).</summary>
    public static void Reapply()
    {
        uint units;
        lock (Gate)
            units = _requestedUnits;

        if (units != 0)
            HoldUnits(units);
    }

    internal const uint Tolerance = 10; // 1 µs: Windows redondea a su rejilla interna

    /// <summary>Petición directa a Windows (la usan los procesos auxiliares, que no tienen interfaz gráfica que la pise).</summary>
    internal static int RawSet(uint units, out uint current) => NtSetTimerResolution(units, true, out current);

    internal static uint RawQueryCurrent()
    {
        NtQueryTimerResolution(out _, out _, out var current);
        return current;
    }

    internal static uint ToUnitsClamped(double milliseconds)
    {
        var info = Query();
        return ToUnits(Math.Clamp(milliseconds, info.FinestMs, info.CoarsestMs));
    }

    internal const long UnitsPerMillisecond = UnitsPerMs;

    private static volatile bool _suspended;

    /// <summary>Retira la petición de este proceso (Windows vuelve a la resolución que pidan los demás).</summary>
    public static void Release()
    {
        lock (Gate)
        {
            // También se olvida lo "pedido" para que la comprobación periódica no lo vuelva a pedir.
            _requestedUnits = 0;
            _lastStatus = 0;

            if (_heldUnits == 0)
                return;

            NtSetTimerResolution(_heldUnits, false, out _);
            _heldUnits = 0;
        }
    }

    /// <summary>
    /// Comprueba lo que Windows usa de verdad y, si es más grueso que lo pedido (otro programa, un cambio de energía,
    /// salir de suspensión…), vuelve a pedirlo. Una sola consulta al sistema: es barato, se llama cada pocos segundos.
    /// Devuelve true si hubo que reaplicarla.
    /// </summary>
    public static bool Reassert()
    {
        // Durante el auto-ajuste se prueban muchos valores seguidos: no se debe interferir.
        if (_suspended)
            return false;

        uint units;
        lock (Gate)
            units = _requestedUnits;

        if (units == 0)
            return false;

        NtQueryTimerResolution(out _, out _, out var current);
        uint held;
        lock (Gate)
            held = _heldUnits;

        // Bien: está en vigor. (Si Windows rechazó la petición, held = 0 y se vuelve a intentar.)
        if (held != 0 && current <= held + Tolerance)
            return false;

        var before = current;
        HoldUnits(units);
        NtQueryTimerResolution(out _, out _, out var after);

        lock (Gate)
        {
            _reasserts++;
            _lastLostUtc = DateTime.UtcNow;
        }

        // Aviso al registro de cambios, sin inundarlo (una vez cada 10 minutos como máximo).
        var now = Environment.TickCount64;
        if (now - _lastWarningTicks > TimeSpan.FromMinutes(10).TotalMilliseconds || _lastWarningTicks == 0)
        {
            _lastWarningTicks = now;
            Warning?.Invoke($"Timer resolution: Windows was using {before / (double)UnitsPerMs:0.0000} ms while {units / (double)UnitsPerMs:0.0000} ms was requested; re-applied (now {after / (double)UnitsPerMs:0.0000} ms, status 0x{_lastStatus:X}).");
        }

        return true;
    }

    private static uint ToUnits(double milliseconds) => (uint)Math.Round(milliseconds * UnitsPerMs);

    // ---------------------------------------------------------------- medición

    /// <summary>Mide <paramref name="samples"/> veces cuánto dura Thread.Sleep(1) más de 1 ms. Bloqueante.</summary>
    public static SleepStats Measure(int samples, CancellationToken cancellationToken = default)
    {
        var thread = Thread.CurrentThread;
        var previousPriority = thread.Priority;
        thread.Priority = ThreadPriority.Highest; // menos ruido de planificación durante la medición

        try
        {
            var deltas = new double[samples];
            var frequency = (double)Stopwatch.Frequency;

            for (var i = 0; i < samples; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var start = Stopwatch.GetTimestamp();
                Thread.Sleep(1);
                var elapsedMs = (Stopwatch.GetTimestamp() - start) * 1000.0 / frequency;
                deltas[i] = elapsedMs - 1.0;
            }

            return Summarize(deltas);
        }
        finally
        {
            thread.Priority = previousPriority;
        }
    }

    public static Task<SleepStats> MeasureAsync(int samples, CancellationToken cancellationToken = default) =>
        Task.Run(() => Measure(samples, cancellationToken), cancellationToken);

    private static SleepStats Summarize(double[] deltas)
    {
        Array.Sort(deltas);
        var count = deltas.Length;
        var avg = deltas.Average();
        var variance = deltas.Sum(d => (d - avg) * (d - avg)) / count;

        // Media recortada: se descarta el 10 % de las esperas más largas (picos de planificación ajenos al temporizador).
        var kept = Math.Max(1, (int)(count * 0.9));
        var trimmed = deltas.Take(kept).Average();
        var p99 = deltas[Math.Min(count - 1, (int)Math.Ceiling(count * 0.99) - 1)];

        return new SleepStats(count, avg, trimmed, deltas[0], deltas[^1], p99, Math.Sqrt(variance));
    }

    // -------------------------------------------------------------- auto-ajuste

    /// <summary>
    /// Busca el valor de resolución con el menor delta REAL en este equipo: mide Sleep(1) con decenas de valores candidatos
    /// (desde la resolución más fina, en pasos de 1 µs y después de 0,1 µs) y se queda con el que menos se pasa.
    /// Deja la petición como estaba antes; quien llama decide si mantener el valor devuelto.
    /// </summary>
    public static Task<TuneResult> AutoTuneAsync(IProgress<double>? progress, CancellationToken cancellationToken) =>
        Task.Run(() => AutoTune(progress, cancellationToken), cancellationToken);

    private static TuneResult AutoTune(IProgress<double>? progress, CancellationToken ct)
    {
        const int coarseStep = 10;     // 1 µs
        const int coarseCount = 41;    // de la resolución más fina hasta +40 µs
        const int coarseSamples = 60;
        const int fineSamples = 160;
        const int fineRadius = 10;     // ±1 µs alrededor del mejor, en pasos de 0,1 µs
        const int finalSamples = 400;

        var finest = ToUnits(Query().FinestMs);
        uint previous;
        lock (Gate)
            previous = _heldUnits;

        var totalSteps = 1 + coarseCount + (fineRadius * 2 + 1) + 1;
        var done = 0;
        void Step() => progress?.Report(++done / (double)totalSteps);

        _suspended = true;
        try
        {
            // 1) Punto de partida: sin ninguna petición de este proceso.
            Release();
            Thread.Sleep(60);
            var baseline = Measure(80, ct);
            Step();

            // 2) Barrido grueso.
            var coarse = new List<(uint Units, double Score)>();
            for (var i = 0; i < coarseCount; i++)
            {
                ct.ThrowIfCancellationRequested();
                var units = finest + (uint)(i * coarseStep);
                HoldUnits(units);
                Thread.Sleep(20); // el cambio se aplica en el siguiente tick del reloj
                coarse.Add((units, Measure(coarseSamples, ct).TrimmedMeanMs));
                Step();
            }

            var center = coarse.OrderBy(c => c.Score).First().Units;

            // 3) Barrido fino alrededor del mejor.
            uint low = center > finest + (uint)fineRadius ? center - (uint)fineRadius : finest;
            var fine = new List<(uint Units, double Score)>();
            for (var units = low; units <= center + (uint)fineRadius; units++)
            {
                ct.ThrowIfCancellationRequested();
                HoldUnits(units);
                Thread.Sleep(20);
                fine.Add((units, Measure(fineSamples, ct).TrimmedMeanMs));
                Step();
            }

            var best = fine.OrderBy(c => c.Score).First().Units;

            // 4) Medición final con el valor elegido.
            HoldUnits(best);
            Thread.Sleep(30);
            var tuned = Measure(finalSamples, ct);
            Step();

            return new TuneResult(best / (double)UnitsPerMs, baseline, tuned, coarse.Count + fine.Count);
        }
        finally
        {
            if (previous != 0)
                HoldUnits(previous);
            else
                Release();

            _suspended = false;
        }
    }
}
