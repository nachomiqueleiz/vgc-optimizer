using System.IO;
using System.Security;
using System.Security.Principal;
using System.Text;
using WinForge.Core.Common;
using WinForge.Services;

namespace WinForge.Core.Platform;

/// <summary>
/// Inicio automático con Windows mediante una tarea programada con privilegios elevados.
/// (La clave Run del registro no sirve: la app exige Administrador y Windows no la lanzaría sin pedir UAC.)
/// La tarea arranca la app con --background, directamente en la bandeja del sistema.
/// </summary>
public static class AutoStart
{
    private const string TaskName = "VGC Optimizer Autostart";
    private const string LegacyTaskName = "WinForge Autostart"; // nombre de la versión anterior
    public const string BackgroundArgument = "--background";

    /// <summary>Argumentos que usa el instalador (se ejecuta con permisos de Administrador).</summary>
    public const string InstallArgument = "--install-autostart";
    public const string RemoveArgument = "--remove-autostart";

    private static bool Exists(string name) => ProcessRunner.RunTool("schtasks.exe", "/Query", "/TN", name).Success;

    public static bool IsEnabled() => Exists(TaskName);

    public static void Enable()
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot determine the executable path.");
        var user = WindowsIdentity.GetCurrent().Name;

        // La tarea de la versión anterior apuntaba al .exe con el nombre viejo: se elimina para no dejar basura.
        if (Exists(LegacyTaskName))
            ProcessRunner.RunTool("schtasks.exe", "/Delete", "/TN", LegacyTaskName, "/F");

        var xml = $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.4" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Description>VGC Optimizer: keeps the timer resolution and RAM automation running in the background.</Description>
              </RegistrationInfo>
              <Triggers>
                <LogonTrigger>
                  <Enabled>true</Enabled>
                  <UserId>{SecurityElement.Escape(user)}</UserId>
                </LogonTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>{SecurityElement.Escape(user)}</UserId>
                  <LogonType>InteractiveToken</LogonType>
                  <RunLevel>HighestAvailable</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>true</AllowHardTerminate>
                <StartWhenAvailable>false</StartWhenAvailable>
                <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
                <IdleSettings>
                  <StopOnIdleEnd>false</StopOnIdleEnd>
                  <RestartOnIdle>false</RestartOnIdle>
                </IdleSettings>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <Hidden>false</Hidden>
                <RunOnlyIfIdle>false</RunOnlyIfIdle>
                <WakeToRun>false</WakeToRun>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>4</Priority>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>{SecurityElement.Escape(exe)}</Command>
                  <Arguments>{BackgroundArgument}</Arguments>
                </Exec>
              </Actions>
            </Task>
            """;

        Directory.CreateDirectory(SettingsService.DataDirectory);
        var path = Path.Combine(SettingsService.DataDirectory, "autostart.xml");
        File.WriteAllText(path, xml, Encoding.Unicode); // schtasks espera UTF-16 con BOM

        try
        {
            var result = ProcessRunner.RunTool("schtasks.exe", "/Create", "/TN", TaskName, "/XML", path, "/F");
            if (!result.Success)
                throw new InvalidOperationException(result.Output);
        }
        finally
        {
            File.Delete(path);
        }
    }

    public static void Disable()
    {
        if (Exists(LegacyTaskName))
            ProcessRunner.RunTool("schtasks.exe", "/Delete", "/TN", LegacyTaskName, "/F");

        if (!IsEnabled())
            return;

        var result = ProcessRunner.RunTool("schtasks.exe", "/Delete", "/TN", TaskName, "/F");
        if (!result.Success)
            throw new InvalidOperationException(result.Output);
    }
}
