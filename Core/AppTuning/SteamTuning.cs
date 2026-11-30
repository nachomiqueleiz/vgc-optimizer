using System.IO;
using Microsoft.Win32;
using WinForge.Core.Common;

namespace WinForge.Core.AppTuning;

/// <summary>
/// Ajustes de Steam que se pueden leer y cambiar de forma fiable desde fuera: que arranque con Windows. (Steam guarda el resto de sus ajustes
/// en archivos que reescribe al cerrarse, así que cambiarlos desde aquí no es seguro.) El Modo Juego ya baja la prioridad de «steamwebhelper».
/// </summary>
public static class SteamTuning
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Steam";
    private const string OriginalKey = "Steam.Autostart";

    public static string? ExePath()
    {
        var path = RegistryAccess.ReadOrNull(RegistryHive.CurrentUser, @"Software\Valve\Steam", "SteamExe") as string
                   ?? (RegistryAccess.ReadOrNull(RegistryHive.CurrentUser, @"Software\Valve\Steam", "SteamPath") is string dir ? Path.Combine(dir.Replace('/', '\\'), "steam.exe") : null);

        return path is not null && File.Exists(path) ? path : null;
    }

    public static bool IsAutostart() => RegistryAccess.ReadOrNull(RegistryHive.CurrentUser, RunKey, ValueName) is string;

    public static bool CanRestore => OriginalStore.Has(OriginalKey);

    /// <summary>Quita o devuelve el arranque con Windows. Al quitarlo guarda el comando exacto que había para poder devolverlo igual.</summary>
    public static void SetAutostart(bool enabled)
    {
        if (!enabled)
        {
            if (RegistryAccess.ReadOrNull(RegistryHive.CurrentUser, RunKey, ValueName) is string command)
            {
                if (!OriginalStore.Has(OriginalKey))
                    OriginalStore.Set(OriginalKey, command);

                RegistryAccess.DeleteValue(RegistryHive.CurrentUser, RunKey, ValueName);
            }

            return;
        }

        var restored = OriginalStore.TryGet(OriginalKey, out var saved) ? saved : (ExePath() is { } exe ? $"\"{exe}\" -silent" : null);
        if (restored is null)
            return;

        RegistryAccess.Write(RegistryHive.CurrentUser, RunKey, ValueName, restored, RegistryValueKind.String);
        OriginalStore.Remove(OriginalKey);
    }
}
