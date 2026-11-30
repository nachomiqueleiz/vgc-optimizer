using System.Diagnostics;
using WinForge.Core.Drivers;

namespace WinForge.Core.Diagnostics;

public enum HealthLevel
{
    Good,
    Warning,
    Bad,
}

/// <summary>Resultado de la prueba de latencia: lo que el sistema pierde por interrupciones, DPC y planificador.</summary>
public sealed record HealthResult(
    int Seconds,
    double AvgDpcPercent,
    double MaxDpcPercent,
    double AvgInterruptPercent,
    double MaxInterruptPercent,
    double AvgDpcRate,
    int Stalls,
    double MaxStallMicros,
    int ProblemDevices,
    int OldDrivers)
{
    /// <summary>
    /// Umbrales prudentes: un «atasco» es un hueco en el que ni siquiera un hilo de máxima prioridad pudo ejecutarse. Más de 1 ms ya puede notarse
    /// como tirón o chasquido; con DPC sostenido por encima de ~3 % casi seguro hay un driver que se porta mal.
    /// </summary>
    public HealthLevel Latency =>
        MaxStallMicros > 4000 || AvgDpcPercent > 5 ? HealthLevel.Bad
        : MaxStallMicros > 1000 || AvgDpcPercent > 2.5 || MaxDpcPercent > 20 ? HealthLevel.Warning
        : HealthLevel.Good;

    public HealthLevel Drivers => ProblemDevices > 0 ? HealthLevel.Bad : OldDrivers > 5 ? HealthLevel.Warning : HealthLevel.Good;
}

/// <summary>
/// «Salud del sistema»: mide durante unos segundos cuánto tiempo se llevan los DPC y las interrupciones (contadores de Windows) y cuánto se
/// retrasa un hilo de máxima prioridad (detector de «atascos», la misma idea que LatencyMon pero sin instalar nada). No dice QUÉ driver
/// es el culpable: para eso hace falta un trazado ETW (por ejemplo LatencyMon). Además cuenta dispositivos con error y drivers antiguos.
/// </summary>
public static class SystemHealth
{
    private const double StallThresholdMicros = 300;

    public static async Task<HealthResult> RunAsync(int seconds, IProgress<double> progress, CancellationToken ct)
    {
        // Contadores de rendimiento (la primera lectura de cada uno siempre es 0).
        using var dpc = new PerformanceCounter("Processor Information", "% DPC Time", "_Total");
        using var interrupt = new PerformanceCounter("Processor Information", "% Interrupt Time", "_Total");
        using var rate = new PerformanceCounter("Processor Information", "DPC Rate", "_Total");
        dpc.NextValue();
        interrupt.NextValue();
        rate.NextValue();

        var stalls = 0;
        double maxStall = 0;
        var stop = false;

        // Detector de atascos en un hilo propio, con la mayor prioridad posible.
        var spinner = new Thread(() =>
        {
            var last = Stopwatch.GetTimestamp();
            var frequency = (double)Stopwatch.Frequency;
            while (!Volatile.Read(ref stop))
            {
                var now = Stopwatch.GetTimestamp();
                var gap = (now - last) * 1_000_000.0 / frequency;
                last = now;
                if (gap > StallThresholdMicros)
                {
                    stalls++;
                    if (gap > maxStall)
                        maxStall = gap;
                }
            }
        })
        { IsBackground = true, Priority = ThreadPriority.Highest };
        spinner.Start();

        var dpcSamples = new List<double>();
        var interruptSamples = new List<double>();
        var rateSamples = new List<double>();
        try
        {
            var samples = seconds * 4;
            for (var i = 0; i < samples; i++)
            {
                await Task.Delay(250, ct);
                dpcSamples.Add(dpc.NextValue());
                interruptSamples.Add(interrupt.NextValue());
                rateSamples.Add(rate.NextValue());
                progress.Report((i + 1) / (double)samples);
            }
        }
        finally
        {
            Volatile.Write(ref stop, true);
            spinner.Join(2000);
        }

        var problems = 0;
        var old = 0;
        try
        {
            problems = await Task.Run(() => DriverService.ReadProblems().Count, ct);
            old = await Task.Run(() => DriverService.ReadInstalled().Count(d => !d.IsBuiltIn && d.AgeYears is > 5), ct);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Text.Json.JsonException)
        {
            // Sin datos de drivers: solo se informa de la latencia.
        }

        return new HealthResult(seconds, Avg(dpcSamples), Max(dpcSamples), Avg(interruptSamples), Max(interruptSamples), Avg(rateSamples), stalls, maxStall, problems, old);
    }

    private static double Avg(List<double> values) => values.Count == 0 ? 0 : values.Average();
    private static double Max(List<double> values) => values.Count == 0 ? 0 : values.Max();
}
