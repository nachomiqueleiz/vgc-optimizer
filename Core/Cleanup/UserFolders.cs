using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32;

namespace WinForge.Core.Cleanup;

/// <summary>
/// Las carpetas personales (AppData\Local, Temp…) del usuario que tiene la sesión abierta. Normalmente coinciden con las del
/// proceso, pero si la app se ejecuta con OTRA cuenta de administrador (el usuario estándar pone la contraseña de un administrador
/// en el aviso de Windows), las del proceso son las de ese administrador y NO las del usuario: limpiar esas no libera nada de lo suyo.
/// </summary>
public static class UserFolders
{
    private const int WtsUserName = 5;
    private const int WtsDomainName = 7;

    [DllImport("kernel32.dll")]
    private static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);

    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WTSQuerySessionInformationW(IntPtr server, uint sessionId, int infoClass, out IntPtr buffer, out uint bytes);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);

    private static readonly Lazy<(string Local, string? OtherUser, string? Sid)> Resolved = new(Resolve);

    /// <summary>AppData\Local del usuario de la sesión.</summary>
    public static string Local => Resolved.Value.Local;

    /// <summary>SID del usuario de la sesión (su papelera es C:\$Recycle.Bin\&lt;SID&gt;).</summary>
    public static string? SessionSid => Resolved.Value.Sid;

    /// <summary>AppData\Local de la cuenta con la que corre el proceso (distinta de <see cref="Local"/> si se elevó con otra cuenta).</summary>
    public static string ProcessLocal => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    /// <summary>"DOMINIO\usuario" de la sesión cuando es otro distinto del que ejecuta la app; null si es el mismo.</summary>
    public static string? SessionUser => Resolved.Value.OtherUser;

    public static string ProcessUser => Environment.UserName;

    private static (string Local, string? OtherUser, string? Sid) Resolve()
    {
        var own = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string? ownSid = null;
        try
        {
            ownSid = WindowsIdentity.GetCurrent().User?.Value;
            if (!ProcessIdToSessionId((uint)Environment.ProcessId, out var session))
                return (own, null, ownSid);

            var user = Query(session, WtsUserName);
            var domain = Query(session, WtsDomainName);
            if (string.IsNullOrEmpty(user) || user.Equals(Environment.UserName, StringComparison.OrdinalIgnoreCase))
                return (own, null, ownSid);

            var sid = new NTAccount(domain ?? Environment.MachineName, user).Translate(typeof(SecurityIdentifier)).Value;
            using var key = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\{sid}");
            if (key?.GetValue("ProfileImagePath", null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not string profile)
                return (own, null, ownSid);

            var local = Path.Combine(Environment.ExpandEnvironmentVariables(profile), "AppData", "Local");
            return Directory.Exists(local) ? (local, $"{domain}\\{user}", sid) : (own, null, ownSid);
        }
        catch (Exception ex) when (ex is IdentityNotMappedException or SystemException or IOException or UnauthorizedAccessException)
        {
            return (own, null, ownSid);
        }
    }

    private static string? Query(uint session, int infoClass)
    {
        if (!WTSQuerySessionInformationW(IntPtr.Zero, session, infoClass, out var buffer, out _))
            return null;

        try
        {
            return Marshal.PtrToStringUni(buffer);
        }
        finally
        {
            WTSFreeMemory(buffer);
        }
    }
}
