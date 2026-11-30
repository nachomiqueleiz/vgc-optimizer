using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

namespace WinForge.Core.Common;

public sealed record ProcessResult(int ExitCode, string StdOut, string StdErr, bool TimedOut)
{
    public bool Success => !TimedOut && ExitCode == 0;

    /// <summary>Salida combinada (stdout + stderr) lista para mostrar en un mensaje de error.</summary>
    public string Output => string.IsNullOrWhiteSpace(StdErr)
        ? StdOut.Trim()
        : (StdOut.Trim() + Environment.NewLine + StdErr.Trim()).Trim();
}

/// <summary>Ejecuta herramientas del sistema (bcdedit, sc, powercfg, schtasks, powershell) sin ventana y capturando la salida.</summary>
public static class ProcessRunner
{
    private static readonly Encoding OemEncoding = CreateOemEncoding();

    private static Encoding CreateOemEncoding()
    {
        try
        {
            // Las herramientas de consola escriben en la página de códigos OEM del SISTEMA (850 en es-ES), no en UTF-8.
            // Se pregunta a Windows directamente: la cultura de la app puede ser otra (p. ej. inglés = 437) y rompería los acentos.
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            var page = (int)GetOEMCP();
            return Encoding.GetEncoding(page > 0 ? page : CultureInfo.InstalledUICulture.TextInfo.OEMCodePage);
        }
        catch (Exception)
        {
            return Encoding.UTF8;
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern uint GetOEMCP();

    /// <summary>Ruta completa a un ejecutable de System32 (evita que se resuelva un .exe del directorio actual).</summary>
    public static string System32(string exe) => Path.Combine(Environment.SystemDirectory, exe);

    /// <param name="outputEncoding">Codificación de la salida del programa; por defecto la OEM de consola. winget y otras herramientas modernas escriben en UTF-8.</param>
    public static ProcessResult Run(string fileName, IEnumerable<string> arguments, int timeoutMs = 30000, Encoding? outputEncoding = null)
    {
        var startInfo = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = outputEncoding ?? OemEncoding,
            StandardErrorEncoding = outputEncoding ?? OemEncoding,
        };

        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = startInfo };
        process.Start();

        // Se leen ambos flujos en paralelo para evitar bloqueos si algún buffer se llena.
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();

        var exited = process.WaitForExit(timeoutMs);
        if (!exited)
        {
            try { process.Kill(entireProcessTree: true); } catch (Exception) { /* ya terminó */ }
        }

        Task.WaitAll(new Task[] { stdout, stderr }, 5000);

        return new ProcessResult(
            exited ? process.ExitCode : -1,
            stdout.IsCompletedSuccessfully ? stdout.Result : string.Empty,
            stderr.IsCompletedSuccessfully ? stderr.Result : string.Empty,
            TimedOut: !exited);
    }

    /// <summary>
    /// Ejecuta una herramienta larga (sfc, DISM, chkdsk…) entregando la salida EN VIVO, línea a línea. Los porcentajes de progreso
    /// llegan separados por «\r» y no por «\n», así que se corta por ambos. Si se cancela, se mata el proceso y todo su árbol.
    /// </summary>
    public static async Task<ProcessResult> RunStreamingAsync(string fileName, IEnumerable<string> arguments, Action<string> onLine,
        CancellationToken cancellation, Encoding? outputEncoding = null)
    {
        var startInfo = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = outputEncoding ?? OemEncoding,
            StandardErrorEncoding = outputEncoding ?? OemEncoding,
        };

        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        process.Start();

        var all = new StringBuilder();
        var sync = new object();

        async Task Pump(StreamReader reader)
        {
            var line = new StringBuilder();
            var buffer = new char[512];
            int read;
            while ((read = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
            {
                for (var i = 0; i < read; i++)
                {
                    var c = buffer[i];
                    if (c is '\r' or '\n')
                    {
                        Flush();
                    }
                    else if (c != '\0')
                    {
                        line.Append(c);
                    }
                }
            }

            Flush();

            void Flush()
            {
                var text = line.ToString().Trim();
                line.Clear();
                if (text.Length == 0)
                    return;

                lock (sync)
                    all.AppendLine(text);

                onLine(text);
            }
        }

        var pumps = Task.WhenAll(Pump(process.StandardOutput), Pump(process.StandardError));

        try
        {
            await process.WaitForExitAsync(cancellation).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (Exception) { /* ya terminó */ }
            await Task.WhenAny(pumps, Task.Delay(2000)).ConfigureAwait(false);
            throw;
        }

        await Task.WhenAny(pumps, Task.Delay(5000)).ConfigureAwait(false);

        string output;
        lock (sync)
            output = all.ToString();

        return new ProcessResult(process.ExitCode, output, string.Empty, TimedOut: false);
    }

    /// <summary>Codificación OEM de la consola (para quien lanza herramientas con salida en vivo).</summary>
    public static Encoding Oem => OemEncoding;

    public static ProcessResult RunTool(string exeInSystem32, params string[] arguments) =>
        Run(System32(exeInSystem32), arguments);

    /// <summary>Ejecuta un script en Windows PowerShell 5.1 (viene en todos los Windows 10/11).</summary>
    public static ProcessResult RunPowerShell(string script, int timeoutMs = 90000)
    {
        var prelude = "$ProgressPreference='SilentlyContinue';$ErrorActionPreference='Stop';";
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(prelude + script));

        var result = Run(
            System32(@"WindowsPowerShell\v1.0\powershell.exe"),
            new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-OutputFormat", "Text", "-EncodedCommand", encoded },
            timeoutMs);

        return result with { StdErr = CleanClixml(result.StdErr) };
    }

    /// <summary>
    /// Con -EncodedCommand PowerShell escribe los errores en formato CLIXML ("#&lt; CLIXML &lt;Objs…"). Se extrae solo el texto
    /// del error para que los mensajes que ve el usuario sean legibles.
    /// </summary>
    private static string CleanClixml(string stderr)
    {
        if (!stderr.StartsWith("#< CLIXML", StringComparison.Ordinal))
            return stderr;

        var messages = System.Text.RegularExpressions.Regex
            .Matches(stderr, "<S S=\"Error\">(.*?)</S>", System.Text.RegularExpressions.RegexOptions.Singleline)
            .Select(m => System.Net.WebUtility.HtmlDecode(m.Groups[1].Value).Replace("_x000D__x000A_", " ").Replace("_x000D_", string.Empty).Trim())
            .Where(m => m.Length > 0);

        // Solo la primera línea suele ser el mensaje; el resto es la ubicación en el script.
        var text = string.Join(" ", messages.Take(1));
        return text.Length > 0 ? text : "PowerShell error";
    }
}
