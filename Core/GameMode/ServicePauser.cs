using System.IO;
using System.Text.Json;
using WinForge.Core.Common;
using WinForge.Services;

namespace WinForge.Core.GameMode;

/// <summary>
/// Detiene servicios de Windows que trabajan en segundo plano (búsqueda, actualizaciones, telemetría…) mientras se juega y los vuelve a
/// iniciar al terminar. Solo detiene los que estaban en marcha y apunta cuáles en disco ANTES de pararlos, así que si la app se cierra a
/// mitad de partida la próxima vez los reactiva. No cambia el tipo de inicio de ningún servicio.
/// </summary>
public static class ServicePauser
{
    /// <summary>Servicios pesados que se pueden parar un rato sin romper nada.</summary>
    public static readonly string[] Services = { "WSearch", "SysMain", "wuauserv", "UsoSvc", "DiagTrack", "DoSvc" };

    private static string StateFile => Path.Combine(SettingsService.DataDirectory, "gamemode-services.json");

    private static bool IsRunning(string service)
    {
        var result = ProcessRunner.RunTool("sc.exe", "query", service);
        return result.StdOut.Contains("RUNNING", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Para los servicios que estén en marcha y devuelve cuáles paró.</summary>
    public static List<string> Pause()
    {
        var running = Services.Where(IsRunning).ToList();
        if (running.Count == 0)
            return running;

        // Primero se apunta, después se para: si algo falla a medias, el estado queda registrado.
        Directory.CreateDirectory(SettingsService.DataDirectory);
        File.WriteAllText(StateFile, JsonSerializer.Serialize(running));

        var stopped = new List<string>();
        foreach (var service in running)
        {
            var result = ProcessRunner.Run(ProcessRunner.System32("sc.exe"), new[] { "stop", service }, 20000);
            if (result.Success)
                stopped.Add(service);
        }

        return stopped;
    }

    /// <summary>Vuelve a iniciar lo que se paró. Seguro de llamar siempre (no hace nada si no se paró nada).</summary>
    public static void Resume()
    {
        try
        {
            if (!File.Exists(StateFile))
                return;

            var services = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(StateFile)) ?? new List<string>();
            foreach (var service in services.Where(s => Services.Contains(s)))
                ProcessRunner.Run(ProcessRunner.System32("sc.exe"), new[] { "start", service }, 20000);

            File.Delete(StateFile);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            ChangeLog.Warning(ex.Message);
        }
    }
}
