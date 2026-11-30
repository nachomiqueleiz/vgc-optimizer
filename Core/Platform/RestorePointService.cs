using WinForge.Core.Common;

namespace WinForge.Core.Platform;

/// <summary>Crea puntos de restauración del sistema (Checkpoint-Computer).</summary>
public static class RestorePointService
{
    public sealed record Outcome(bool Success, string Message);

    /// <summary>
    /// Windows limita los puntos de restauración a uno cada 24 h (SystemRestorePointCreationFrequency).
    /// Se pone temporalmente a 0 para que el botón funcione siempre y se restaura el valor anterior al terminar.
    /// Si la Protección del sistema está desactivada se activa en la unidad del sistema y se reintenta.
    /// </summary>
    public static Task<Outcome> CreateAsync(string description) => Task.Run(() => Create(description));

    private static Outcome Create(string description)
    {
        var safeDescription = description.Replace("'", "''");

        var script = $@"
$desc = '{safeDescription}'
$key = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore'
$name = 'SystemRestorePointCreationFrequency'
$old = (Get-ItemProperty -Path $key -Name $name -ErrorAction SilentlyContinue).$name
Set-ItemProperty -Path $key -Name $name -Value 0 -Type DWord
try {{
    function Test-Created {{ [bool](Get-ComputerRestorePoint -ErrorAction SilentlyContinue | Where-Object {{ $_.Description -eq $desc }}) }}
    try {{ Checkpoint-Computer -Description $desc -RestorePointType 'MODIFY_SETTINGS' -WarningAction SilentlyContinue }} catch {{ }}
    if (-not (Test-Created)) {{
        Enable-ComputerRestore -Drive ""$($env:SystemDrive)\""
        Checkpoint-Computer -Description $desc -RestorePointType 'MODIFY_SETTINGS' -WarningAction SilentlyContinue
    }}
    if (-not (Test-Created)) {{ throw 'The restore point was not created.' }}
}} finally {{
    if ($null -eq $old) {{ Remove-ItemProperty -Path $key -Name $name -ErrorAction SilentlyContinue }}
    else {{ Set-ItemProperty -Path $key -Name $name -Value $old -Type DWord }}
}}
";

        try
        {
            var result = ProcessRunner.RunPowerShell(script, timeoutMs: 180000);
            return result.Success
                ? new Outcome(true, string.Empty)
                : new Outcome(false, result.Output);
        }
        catch (Exception ex)
        {
            return new Outcome(false, ex.Message);
        }
    }
}
