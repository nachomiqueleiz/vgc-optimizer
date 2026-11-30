using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace WinForge.Core.Platform;

/// <summary>Barra de título oscura (DWM) para que la ventana nativa case con el tema.</summary>
public static class WindowStyling
{
    private const int DwmaUseImmersiveDarkMode = 20;
    private const int DwmaCaptionColor = 35; // Windows 11
    private const int DwmaTextColor = 36;    // Windows 11

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    public static void ApplyDarkTitleBar(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
            return;

        var dark = 1;
        DwmSetWindowAttribute(hwnd, DwmaUseImmersiveDarkMode, ref dark, sizeof(int));

        // COLORREF = 0x00BBGGRR. #0B0C10 → R=0x0B, G=0x0C, B=0x10
        var caption = 0x00100C0B;
        DwmSetWindowAttribute(hwnd, DwmaCaptionColor, ref caption, sizeof(int));

        // #E6E6EA
        var text = 0x00EAE6E6;
        DwmSetWindowAttribute(hwnd, DwmaTextColor, ref text, sizeof(int));
    }
}
