using System.Diagnostics;
using System.IO;
using System.Text.Json;
using WinForge.Core.Common;

namespace WinForge.Core.Diagnostics;

/// <summary>Resultado de la última vez que Windows probó la RAM: sin errores, con errores, o un aviso de que no pudo terminar.</summary>
public sealed record MemoryTestResult(DateTime Time, MemoryTestOutcome Outcome);

public enum MemoryTestOutcome
{
    NoErrors,
    Errors,
    Other,
}

/// <summary>
/// Diagnóstico de memoria de Windows (mdsched.exe). La prueba real la hace Windows antes de cargar el sistema; aquí solo se lanza su asistente
/// (que pregunta si reiniciar ahora o al próximo inicio) y se lee el resultado que Windows deja en el registro de eventos del sistema.
/// </summary>
public static class MemoryTest
{
    /// <summary>Abre el asistente de Windows. No reinicia nada por su cuenta: el reinicio lo elige la persona en la ventana de Windows.</summary>
    public static bool Launch()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "MdSched.exe"),
                UseShellExecute = true,
            });
            return process is not null;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Último resultado guardado por Windows (evento 1201 = sin errores, 1202 = errores). Null si nunca se ha hecho la prueba.</summary>
    public static MemoryTestResult? ReadLast()
    {
        const string script = """
            $e = Get-WinEvent -FilterHashtable @{ LogName = 'System'; ProviderName = 'Microsoft-Windows-MemoryDiagnostics-Results' } -MaxEvents 1 -ErrorAction SilentlyContinue
            if ($e) { ConvertTo-Json -Compress -InputObject ([pscustomobject]@{ Id = [int]$e.Id; Time = $e.TimeCreated.ToString('o') }) }
            """;

        try
        {
            var result = ProcessRunner.RunPowerShell(script, 60000);
            var text = result.StdOut.Trim();
            if (!result.Success || text.Length == 0)
                return null;

            using var document = JsonDocument.Parse(text);
            var id = document.RootElement.GetProperty("Id").GetInt32();
            var time = DateTime.Parse(document.RootElement.GetProperty("Time").GetString()!, null, System.Globalization.DateTimeStyles.RoundtripKind).ToLocalTime();
            var outcome = id switch
            {
                1201 => MemoryTestOutcome.NoErrors,
                1202 => MemoryTestOutcome.Errors,
                _ => MemoryTestOutcome.Other,
            };
            return new MemoryTestResult(time, outcome);
        }
        catch
        {
            return null;
        }
    }
}
