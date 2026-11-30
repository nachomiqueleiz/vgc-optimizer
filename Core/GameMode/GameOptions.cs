using Microsoft.Win32;
using WinForge.Core.Common;

namespace WinForge.Core.GameMode;

/// <summary>
/// Ajustes permanentes por juego, los mismos que Windows ofrece en «Propiedades → Compatibilidad» y «Configuración de gráficos»:
/// prioridad de CPU alta al abrir el juego (Image File Execution Options), gráfica de alto rendimiento y optimizaciones de pantalla
/// completa desactivadas. Cada uno se lee del registro (estado real) y se puede quitar.
/// </summary>
public static class GameOptions
{
    private const string Ifeo = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options";
    private const string GpuKey = @"Software\Microsoft\DirectX\UserGpuPreferences";
    private const string LayersKey = @"Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers";
    private const string FsoFlag = "DISABLEDXMAXIMIZEDWINDOWEDMODE";

    private static string ExeName(string game) => game.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? game : game + ".exe";

    // ------------------------------------------------------------- prioridad de CPU

    private static string PerfKey(string game) => $@"{Ifeo}\{ExeName(game)}\PerfOptions";

    /// <summary>Windows abre este programa siempre con prioridad de CPU alta (no hace falta que la app esté abierta). Necesita Administrador.</summary>
    public static bool IsCpuHigh(string game) =>
        RegistryAccess.ReadOrNull(RegistryHive.LocalMachine, PerfKey(game), "CpuPriorityClass") is int value && value == 3;

    public static void SetCpuHigh(string game, bool on)
    {
        if (on)
            RegistryAccess.Write(RegistryHive.LocalMachine, PerfKey(game), "CpuPriorityClass", 3, RegistryValueKind.DWord);
        else
            RegistryAccess.DeleteValue(RegistryHive.LocalMachine, PerfKey(game), "CpuPriorityClass");
    }

    /// <summary>Windows abre este programa siempre con prioridad de DISCO alta (IoPriority = 3 en Image File Execution Options). Necesita Administrador.</summary>
    public static bool IsIoHigh(string game) =>
        RegistryAccess.ReadOrNull(RegistryHive.LocalMachine, PerfKey(game), "IoPriority") is int value && value == 3;

    public static void SetIoHigh(string game, bool on)
    {
        if (on)
            RegistryAccess.Write(RegistryHive.LocalMachine, PerfKey(game), "IoPriority", 3, RegistryValueKind.DWord);
        else
            RegistryAccess.DeleteValue(RegistryHive.LocalMachine, PerfKey(game), "IoPriority");
    }

    // ----------------------------------------------------------- gráfica de alto rendimiento

    public static bool IsGpuHigh(string path) =>
        RegistryAccess.ReadOrNull(RegistryHive.CurrentUser, GpuKey, path) is string value && value.Contains("GpuPreference=2", StringComparison.OrdinalIgnoreCase);

    public static void SetGpuHigh(string path, bool on)
    {
        if (on)
            RegistryAccess.Write(RegistryHive.CurrentUser, GpuKey, path, "GpuPreference=2;", RegistryValueKind.String);
        else
            RegistryAccess.DeleteValue(RegistryHive.CurrentUser, GpuKey, path);
    }

    // ------------------------------------------- optimizaciones de pantalla completa

    private static List<string> Flags(string path)
    {
        var value = RegistryAccess.ReadOrNull(RegistryHive.CurrentUser, LayersKey, path) as string ?? string.Empty;
        return value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(f => f != "~").ToList();
    }

    public static bool IsFsoOff(string path) => Flags(path).Contains(FsoFlag, StringComparer.OrdinalIgnoreCase);

    public static void SetFsoOff(string path, bool off)
    {
        var flags = Flags(path);
        flags.RemoveAll(f => f.Equals(FsoFlag, StringComparison.OrdinalIgnoreCase));
        if (off)
            flags.Add(FsoFlag);

        if (flags.Count == 0)
            RegistryAccess.DeleteValue(RegistryHive.CurrentUser, LayersKey, path);
        else
            RegistryAccess.Write(RegistryHive.CurrentUser, LayersKey, path, "~ " + string.Join(' ', flags), RegistryValueKind.String);
    }
}
