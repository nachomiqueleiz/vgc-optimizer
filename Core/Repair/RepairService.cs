using System.Text;
using System.Text.RegularExpressions;
using WinForge.Core.Common;

namespace WinForge.Core.Repair;

/// <summary>Lo que ve la interfaz mientras una reparación corre.</summary>
/// <param name="Fraction">Avance total 0‑1, o null si la herramienta no informa porcentajes (barra indeterminada).</param>
public sealed record RepairProgress(int Step, int StepCount, string LabelKey, double? Fraction, string? Line, bool IsProgressLine);

public sealed record RepairOutcome(bool Success, bool Cancelled, int ExitCode, string Output, string? Failure);

/// <summary>Ejecuta las reparaciones de <see cref="RepairCatalog"/> con las herramientas reales de Windows, mostrando su salida en vivo.</summary>
public static class RepairService
{
    // «Verification 45% complete.», «[=====  35.0% =====]», «Progreso: 12%»…
    private static readonly Regex Percent = new(@"(\d{1,3})(?:[.,](\d+))?\s*%", RegexOptions.Compiled);

    public static async Task<RepairOutcome> RunAsync(RepairAction action, IProgress<RepairProgress> progress, CancellationToken cancellation)
    {
        IReadOnlyList<RepairStep> steps;
        try
        {
            steps = action.Steps();
        }
        catch (Exception ex)
        {
            return new RepairOutcome(false, false, -1, string.Empty, ex.Message);
        }

        var log = new StringBuilder();
        var lastExit = 0;

        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            var index = i;
            double? stepFraction = null;

            progress.Report(new RepairProgress(index + 1, steps.Count, step.LabelKey, (double)index / steps.Count, null, false));

            void OnLine(string line)
            {
                var match = Percent.Match(line);
                var isProgress = false;
                if (match.Success && int.TryParse(match.Groups[1].Value, out var whole) && whole is >= 0 and <= 100)
                {
                    var value = whole;
                    if (match.Groups[2].Success && double.TryParse("0." + match.Groups[2].Value, System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out var decimals) && whole < 100)
                        stepFraction = (whole + decimals) / 100.0;
                    else
                        stepFraction = value / 100.0;

                    // Una línea que es solo una barra de progreso no aporta nada al registro.
                    isProgress = line.Length < 70;
                }

                if (!isProgress)
                    lock (log)
                        log.AppendLine(line);

                var overall = stepFraction is { } f ? (index + f) / steps.Count : (double?)null;
                progress.Report(new RepairProgress(index + 1, steps.Count, step.LabelKey, overall ?? (double)index / steps.Count, line, isProgress));
            }

            try
            {
                var result = await ProcessRunner.RunStreamingAsync(step.File, step.Args, OnLine, cancellation,
                    step.Utf16 ? Encoding.Unicode : null).ConfigureAwait(false);
                lastExit = result.ExitCode;

                if (result.ExitCode != 0 && !step.Optional)
                    return Finish(false, result.ExitCode);
            }
            catch (OperationCanceledException)
            {
                return new RepairOutcome(false, true, -1, Snapshot(), null);
            }
            catch (Exception ex)
            {
                return new RepairOutcome(false, false, -1, Snapshot(), ex.Message);
            }
        }

        return Finish(true, lastExit);

        RepairOutcome Finish(bool ok, int exit) => new(ok, false, exit, Snapshot(), null);

        string Snapshot()
        {
            lock (log)
                return log.ToString().Trim();
        }
    }
}
