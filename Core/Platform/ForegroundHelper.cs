using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace WinForge.Core.Platform;

/// <summary>
/// Hace que las ventanas de programas que lanza esta app (el asistente de un desinstalador, por ejemplo) aparezcan delante
/// y a la vista, en vez de quedarse detrás o minimizadas en la barra de tareas.
/// </summary>
public static class ForegroundHelper
{
    private const int AsfwAny = -1;
    private const int SwRestore = 9;
    private const int GwOwner = 4;
    private const int GwlExStyle = -20;
    private const long WsExToolWindow = 0x80;
    private const long WsExNoActivate = 0x08000000;

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int command);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(int processId);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hwnd, int command);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint attach, uint attachTo, bool attachFlag);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, StringBuilder name, int max);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    /// <summary>
    /// Se llama justo ANTES de lanzar el programa: permite que cualquier proceso tome el primer plano (la app tiene ese derecho
    /// ahora mismo porque el usuario acaba de pulsar un botón) y devuelve las ventanas que ya existían.
    /// </summary>
    public static HashSet<IntPtr> Prepare()
    {
        try { AllowSetForegroundWindow(AsfwAny); } catch (Exception) { /* sin ayuda extra: el vigilante lo intenta igual */ }
        return TopLevelWindows();
    }

    /// <summary>
    /// Vigila unos segundos las ventanas nuevas de otros programas y trae cada una al frente (si estaba minimizada, la restaura).
    /// Termina sola: pasados unos segundos sin ventanas nuevas, o al cabo de <paramref name="seconds"/>.
    /// </summary>
    public static Task WatchAsync(HashSet<IntPtr> existing, int seconds = 25) => Task.Run(async () =>
    {
        var ownPid = Environment.ProcessId;
        var brought = new Dictionary<IntPtr, DateTime>();
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        DateTime? lastFound = null;

        while (DateTime.UtcNow < deadline)
        {
            try
            {
                foreach (var hwnd in TopLevelWindows())
                {
                    if (existing.Contains(hwnd) || brought.ContainsKey(hwnd) || !IsCandidate(hwnd, ownPid))
                        continue;

                    brought[hwnd] = DateTime.UtcNow;
                    lastFound = DateTime.UtcNow;
                    Show(hwnd);
                }

                // Algunos programas se crean y se minimizan a sí mismos un instante después: durante unos segundos
                // se vuelve a restaurar la ventana si quedó minimizada.
                foreach (var (hwnd, since) in brought)
                {
                    if ((DateTime.UtcNow - since).TotalSeconds < 5 && IsIconic(hwnd))
                    Show(hwnd);
                }
            }
            catch (Exception)
            {
                // Vigilar es un extra: si algo falla, el programa ya está abierto y se encuentra en la barra de tareas.
            }

            // Ya apareció algo y lleva 6 s sin ventanas nuevas: se deja de vigilar.
            if (lastFound is { } last && (DateTime.UtcNow - last).TotalSeconds > 6)
                break;

            await Task.Delay(300);
        }
    });

    private static HashSet<IntPtr> TopLevelWindows()
    {
        var result = new HashSet<IntPtr>();
        EnumWindows((hwnd, _) =>
        {
            if (IsWindowVisible(hwnd))
                result.Add(hwnd);

            return true;
        }, IntPtr.Zero);
        return result;
    }

    private static bool IsCandidate(IntPtr hwnd, int ownPid)
    {
        GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == 0 || pid == ownPid)
            return false;

        if (GetWindow(hwnd, GwOwner) != IntPtr.Zero)
            return false;

        var style = GetWindowLongPtr(hwnd, GwlExStyle).ToInt64();
        if ((style & (WsExToolWindow | WsExNoActivate)) != 0)
            return false;

        // Una ventana minimizada mide casi nada (su rectángulo está fuera de pantalla): el tamaño solo cuenta si está a la vista.
        if (!IsIconic(hwnd) && (!GetWindowRect(hwnd, out var rect) || rect.Right - rect.Left < 120 || rect.Bottom - rect.Top < 80))
            return false;

        var name = new StringBuilder(128);
        GetClassName(hwnd, name, name.Capacity);
        var className = name.ToString();
        if (className.StartsWith("Shell_", StringComparison.Ordinal) || className.Contains("IME", StringComparison.Ordinal)
            || className is "tooltips_class32" or "Progman" or "WorkerW" or "ApplicationFrameWindow" or "Windows.UI.Core.CoreWindow")
            return false;

        try
        {
            using var process = Process.GetProcessById((int)pid);
            // El Explorador de Windows abre ventanas por su cuenta (carpetas…): no son del programa lanzado.
            return !string.Equals(Path.GetFileNameWithoutExtension(process.ProcessName), "explorer", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Restaura la ventana si estaba minimizada y la trae delante, aunque Windows proteja el primer plano.</summary>
    private static void Show(IntPtr hwnd)
    {
        if (IsIconic(hwnd))
            ShowWindow(hwnd, SwRestore);

        var foreground = GetForegroundWindow();
        var foregroundThread = foreground == IntPtr.Zero ? 0 : GetWindowThreadProcessId(foreground, out _);
        var ownThread = GetCurrentThreadId();
        var attached = foregroundThread != 0 && foregroundThread != ownThread && AttachThreadInput(ownThread, foregroundThread, true);
        try
        {
            BringWindowToTop(hwnd);
            SetForegroundWindow(hwnd);
        }
        finally
        {
            if (attached)
                AttachThreadInput(ownThread, foregroundThread, false);
        }
    }
}
