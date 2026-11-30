using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using WinForge.Core.Memory;

namespace WinForge.Core.Platform;

/// <summary>
/// Procesos auxiliares de la resolución del temporizador. Son este mismo .exe lanzado con un argumento y SIN ninguna
/// interfaz gráfica: no cargan WPF. Es necesario porque WPF pide y retira su propia resolución de 1 ms mientras anima la
/// ventana, y eso pisa la petición del proceso (por eso la resolución se perdía al cerrar o animar la ventana).
/// Un proceso que no tiene ventana mantiene su petición sin que nada la toque.
/// </summary>
internal static class TimerWorker
{
    public const string HolderArgument = "--timer-holder";
    public const string TuneArgument = "--timer-tune";
    public const string ParentArgument = "--parent";

    private static string? Value(string[] args, string name)
    {
        var index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }

    private static void Write(string line)
    {
        using var output = Console.OpenStandardOutput();
        var bytes = Encoding.UTF8.GetBytes(line + "\n");
        output.Write(bytes, 0, bytes.Length);
        output.Flush();
    }

    /// <summary>Se cierra solo cuando se cierra el proceso principal (así nunca queda huérfano pidiendo una resolución).</summary>
    private static Process? WatchParent(string[] args)
    {
        if (!int.TryParse(Value(args, ParentArgument), out var pid))
            return null;

        try
        {
            return Process.GetProcessById(pid);
        }
        catch (ArgumentException)
        {
            return null; // el principal ya no existe
        }
    }

    /// <summary>Pide la resolución y la mantiene hasta que se cierre el proceso principal.</summary>
    public static int RunHolder(string[] args)
    {
        if (!uint.TryParse(Value(args, HolderArgument), out var units) || units == 0)
            return 2;

        var parent = WatchParent(args);
        if (parent is null)
            return 3;

        TimerResolution.OptOutOfTimerThrottling();
        var status = TimerResolution.RawSet(units, out _);
        Write(status >= 0 ? $"OK {status}" : $"ERR {status}");
        if (status < 0)
            return 1;

        // Un proceso que solo espera no necesita memoria: se devuelve casi toda a Windows.
        MemoryNative.EmptyWorkingSet(MemoryNative.GetCurrentProcess());

        // Cada 5 s comprueba que Windows sigue usando lo pedido y, si no, lo vuelve a pedir. Una consulta, coste nulo.
        while (!parent.WaitForExit(5000))
        {
            if (TimerResolution.RawQueryCurrent() > units + TimerResolution.Tolerance)
                TimerResolution.RawSet(units, out _);
        }

        return 0;
    }

    /// <summary>Auto-ajuste del delta de Sleep(1) en un proceso sin ventana: así ninguna animación contamina la medición.</summary>
    public static int RunTune(string[] args)
    {
        var parent = WatchParent(args);
        if (parent is null)
            return 3;

        // Si el principal se cierra a mitad del ajuste, este proceso también.
        _ = Task.Run(() =>
        {
            parent.WaitForExit();
            Environment.Exit(4);
        });

        TimerResolution.OptOutOfTimerThrottling();
        var progress = new DirectProgress(value => Write("P " + value.ToString("0.####", CultureInfo.InvariantCulture)));
        var result = TimerResolution.AutoTuneAsync(progress, CancellationToken.None).GetAwaiter().GetResult();
        Write("R " + JsonSerializer.Serialize(result));
        return 0;
    }

    /// <summary>IProgress que escribe en el momento (Progress&lt;T&gt; reordena los avisos al usar hilos del grupo).</summary>
    private sealed class DirectProgress : IProgress<double>
    {
        private readonly Action<double> _report;

        public DirectProgress(Action<double> report) => _report = report;

        public void Report(double value) => _report(value);
    }
}
