using System.IO;
using System.Text.Json;
using Microsoft.Win32;
using WinForge.Core.Common;
using WinForge.Services;

namespace WinForge.Core.GameMode;

/// <summary>
/// Silencia las notificaciones de Windows mientras se juega: es el mismo interruptor de «Configuración → Sistema → Notificaciones»
/// («Recibir notificaciones de aplicaciones y otros remitentes»). El valor original se guarda en disco ANTES de tocarlo, así que
/// si la app se cierra a mitad de partida, la próxima vez se restaura solo.
/// </summary>
public static class ToastSilencer
{
    private const string Key = @"Software\Microsoft\Windows\CurrentVersion\PushNotifications";
    private const string ValueName = "ToastEnabled";

    private static string RecoveryFile => Path.Combine(SettingsService.DataDirectory, "gamemode-toasts.json");

    public static bool IsSilenced => RegistryAccess.ReadOrNull(RegistryHive.CurrentUser, Key, ValueName) is int value && value == 0;

    public static void Silence()
    {
        try
        {
            // Si ya hay una copia en disco es de una sesión anterior que no llegó a restaurar: ESA es la original, no se pisa.
            if (!File.Exists(RecoveryFile))
            {
                Directory.CreateDirectory(SettingsService.DataDirectory);
                File.WriteAllText(RecoveryFile, JsonSerializer.Serialize(RegistryAccess.Capture(RegistryHive.CurrentUser, Key, ValueName)));
            }

            RegistryAccess.Write(RegistryHive.CurrentUser, Key, ValueName, 0, RegistryValueKind.DWord);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or System.Security.SecurityException)
        {
            ChangeLog.Warning(ex.Message);
        }
    }

    /// <summary>Devuelve las notificaciones a como estaban. Seguro de llamar siempre (no hace nada si no se había silenciado).</summary>
    public static void Restore()
    {
        try
        {
            if (!File.Exists(RecoveryFile))
                return;

            var original = JsonSerializer.Deserialize<RegOriginal>(File.ReadAllText(RecoveryFile));
            if (original is not null)
                RegistryAccess.Restore(original);

            File.Delete(RecoveryFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or System.Security.SecurityException)
        {
            ChangeLog.Warning(ex.Message);
        }
    }
}
