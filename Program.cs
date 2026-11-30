using System.Runtime.CompilerServices;
using WinForge.Core.Platform;

namespace WinForge;

/// <summary>
/// Punto de entrada. El mismo .exe también funciona como proceso auxiliar de la resolución del temporizador
/// (<c>--timer-holder</c> / <c>--timer-tune</c>): en ese caso NO se carga WPF (ni ventana ni nada), que es justo lo que lo
/// hace fiable. Ver <see cref="TimerWorker"/>.
/// </summary>
public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (Array.IndexOf(args, TimerWorker.HolderArgument) >= 0)
            return TimerWorker.RunHolder(args);

        if (Array.IndexOf(args, TimerWorker.TuneArgument) >= 0)
            return TimerWorker.RunTune(args);

        return RunApp();
    }

    // En un método aparte y sin "inlining": así el auxiliar nunca llega a cargar las clases de WPF.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunApp()
    {
        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
