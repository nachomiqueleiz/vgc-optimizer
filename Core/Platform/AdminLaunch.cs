using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using Microsoft.Win32;
using WinForge.Core.Common;

namespace WinForge.Core.Platform;

/// <summary>
/// "Abrir siempre como administrador". Se hace de dos formas a la vez:
///  1) La misma marca que la casilla "Ejecutar como administrador" de Propiedades → Compatibilidad del .exe
///     (clave AppCompatFlags\Layers del usuario): así Windows lo eleva él mismo al abrir el acceso directo.
///  2) Si aun así arranca sin elevar (primera vez, otro acceso directo…), la app se reinicia elevada sola.
/// </summary>
public static class AdminLaunch
{
    private const string LayersKey = @"Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers";
    private const string Flag = "RUNASADMIN";

    /// <summary>Argumento para no reiniciar elevado (pruebas y diagnóstico).</summary>
    public const string NoElevateArgument = "--no-elevate";

    /// <summary>Pone o quita la marca "ejecutar como administrador" del .exe respetando cualquier otra marca de compatibilidad.</summary>
    public static void Apply(bool enabled)
    {
        var exe = Environment.ProcessPath;
        if (exe is null)
            return;

        try
        {
            var current = RegistryAccess.ReadOrNull(RegistryHive.CurrentUser, LayersKey, exe) as string ?? string.Empty;
            var flags = current.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(f => f != "~").ToList();
            var has = flags.Contains(Flag, StringComparer.OrdinalIgnoreCase);

            if (enabled == has)
                return;

            if (enabled)
                flags.Add(Flag);
            else
                flags.RemoveAll(f => f.Equals(Flag, StringComparison.OrdinalIgnoreCase));

            if (flags.Count == 0)
                RegistryAccess.DeleteValue(RegistryHive.CurrentUser, LayersKey, exe);
            else
                RegistryAccess.Write(RegistryHive.CurrentUser, LayersKey, exe, "~ " + string.Join(' ', flags), RegistryValueKind.String);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            // Sin permiso en el registro del usuario: sigue funcionando el reinicio elevado de la propia app.
        }
    }

    /// <summary>Vuelve a lanzar esta misma aplicación pidiendo elevación (aviso de Control de cuentas). false si el usuario lo rechaza.</summary>
    public static bool TryRestartElevated(IEnumerable<string> arguments)
    {
        var exe = Environment.ProcessPath;
        if (exe is null)
            return false;

        try
        {
            var info = new ProcessStartInfo(exe)
            {
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = Path.GetDirectoryName(exe) ?? Environment.CurrentDirectory,
            };

            foreach (var argument in arguments)
                info.ArgumentList.Add(argument);

            Process.Start(info);
            return true;
        }
        catch (Win32Exception)
        {
            return false; // el usuario canceló el aviso de elevación (error 1223) o no hay permiso
        }
    }
}
