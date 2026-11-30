using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using WinForge.Core.Common;
using WinForge.Services;

namespace WinForge.Core.Overlay;

/// <summary>Los FPS reales de un programa que está dibujando fotogramas en pantalla.</summary>
/// <param name="Low1Fps">FPS del 1 % de fotogramas más lentos de los últimos 10 s ("1 % low"): mide los tirones.</param>
public sealed record FrameStats(string Application, double Fps, double FrameMs, double? Low1Fps);

/// <summary>
/// FPS reales con PresentMon (Intel, código abierto, MIT): lee los eventos de presentación de Windows (ETW) de todos los programas, sin inyectarse
/// en ningún juego, y de ahí salen FPS, tiempo por fotograma y los tirones. Es una sola herramienta firmada por Intel que esta app descarga y
/// comprueba; necesita permisos de Administrador para escuchar esos eventos. Se detiene sola al cerrar la app.
/// </summary>
public sealed class FrameMonitor : IDisposable
{
    private const string SessionName = "VGCOptimizerOverlay";
    private const double WindowSeconds = 10;

    private readonly object _gate = new();
    private readonly Dictionary<string, FrameRing> _apps = new(StringComparer.OrdinalIgnoreCase);
    private Process? _process;
    private string _lastError = string.Empty;
    private double _latestTime;
    private double _lastArrival;

    public static string ToolsFolder => Path.Combine(SettingsService.DataDirectory, "tools");
    public static string ExePath => Path.Combine(ToolsFolder, "PresentMon.exe");
    public static bool IsInstalled => File.Exists(ExePath);

    public bool IsRunning => _process is { HasExited: false };

    /// <summary>Último motivo por el que no arrancó (p. ej. falta de permisos); vacío si todo va bien.</summary>
    public string LastError => _lastError;

    // ------------------------------------------------------------------ ejecución

    /// <summary>Empieza a escuchar fotogramas. Devuelve false si no está instalado o no pudo arrancar (ver <see cref="LastError"/>).</summary>
    public bool Start()
    {
        if (IsRunning)
            return true;

        if (!IsInstalled)
        {
            _lastError = "not-installed";
            return false;
        }

        _lastError = string.Empty;
        var info = new ProcessStartInfo(ExePath)
        {
            Arguments = $"--output_stdout --no_console_stats --stop_existing_session --session_name {SessionName} --v1_metrics --no_track_input --no_track_gpu",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        try
        {
            var process = Process.Start(info);
            if (process is null)
            {
                _lastError = "start-failed";
                return false;
            }

            ChildJob.Add(process);
            _process = process;
            _ = Task.Run(() => ReadOutput(process));
            _ = Task.Run(() => ReadErrors(process));
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            _lastError = ex.Message;
            return false;
        }
    }

    public void Stop()
    {
        var process = _process;
        _process = null;
        if (process is null)
            return;

        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Ya había terminado.
        }
        finally
        {
            process.Dispose();
        }

        lock (_gate)
        {
            _apps.Clear();
            _latestTime = 0;
            _lastArrival = 0;
        }
    }

    public void Dispose() => Stop();

    private void ReadErrors(Process process)
    {
        try
        {
            var text = process.StandardError.ReadToEnd();
            if (text.Contains("access denied", StringComparison.OrdinalIgnoreCase) || text.Contains("administrative privileges", StringComparison.OrdinalIgnoreCase))
                _lastError = "access-denied";
            else if (text.Contains("error", StringComparison.OrdinalIgnoreCase))
                _lastError = text.Split('\n').FirstOrDefault(l => l.Contains("error", StringComparison.OrdinalIgnoreCase))?.Trim() ?? "error";
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            // El proceso se cerró.
        }
    }

    /// <summary>Lee el CSV que escribe PresentMon: una línea por fotograma presentado, de cualquier programa.</summary>
    private void ReadOutput(Process process)
    {
        try
        {
            var reader = process.StandardOutput;
            var header = reader.ReadLine();
            if (header is null)
                return;

            // La primera línea puede empezar con una marca de codificación (BOM) invisible: se quita, o «Application» no coincidiría.
            var columns = header.TrimStart('﻿').Split(',').Select(c => c.Trim()).ToArray();
            var timeColumn = Array.FindIndex(columns, c => c.Equals("TimeInSeconds", StringComparison.OrdinalIgnoreCase) || c.Equals("CPUStartTime", StringComparison.OrdinalIgnoreCase));
            var appColumn = Array.FindIndex(columns, c => c.Equals("Application", StringComparison.OrdinalIgnoreCase));
            var msColumn = Array.FindIndex(columns, c => c.Equals("MsBetweenPresents", StringComparison.OrdinalIgnoreCase) || c.Equals("FrameTime", StringComparison.OrdinalIgnoreCase));
            if (appColumn < 0 || msColumn < 0)
            {
                _lastError = "unexpected-output";
                return;
            }

            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                if (line.Length < 8)
                    continue;

                var parts = line.Split(',');
                if (parts.Length <= Math.Max(appColumn, msColumn)
                    || !double.TryParse(parts[msColumn], NumberStyles.Float, CultureInfo.InvariantCulture, out var ms) || ms <= 0 || ms > 5000)
                {
                    continue;
                }

                // PresentMon escribe en bloques cada 1–3 s (la salida por tubería va con búfer), así que la hora de LLEGADA de una línea no sirve:
                // se usa la hora del propio fotograma (TimeInSeconds), que es exacta.
                var arrival = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
                var time = timeColumn >= 0 && timeColumn < parts.Length
                           && double.TryParse(parts[timeColumn], NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
                    ? seconds
                    : arrival;

                var app = parts[appColumn];
                lock (_gate)
                {
                    if (!_apps.TryGetValue(app, out var ring))
                        _apps[app] = ring = new FrameRing();

                    ring.Add(time, ms);
                    if (time > _latestTime)
                        _latestTime = time;

                    _lastArrival = arrival;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
        {
            // El proceso terminó.
        }
    }

    // ------------------------------------------------------------------ lectura

    /// <summary>
    /// FPS del programa pedido (el que tienes delante) si está dibujando; si no, null. Con "foreground" vacío devuelve el que más fotogramas da.
    /// Los programas de Windows que dibujan solos (el escritorio) y esta propia app no cuentan.
    /// </summary>
    public FrameStats? Read(string foreground)
    {
        lock (_gate)
        {
            // Si PresentMon lleva un buen rato sin entregar nada (se cerró o se colgó), no hay datos fiables.
            var sinceLast = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency - _lastArrival;
            if (_lastArrival <= 0 || sinceLast > 8)
                return null;

            // «Ahora» es la hora del último fotograma recibido de cualquier programa (el escritorio siempre dibuja): así los bloques de salida no distorsionan.
            var now = _latestTime;
            FrameStats? best = null;
            foreach (var (app, ring) in _apps)
            {
                if (IsIgnored(app))
                    continue;

                var stats = ring.Read(app, now);
                if (stats is null)
                    continue;

                if (foreground.Length > 0 && app.Equals(foreground, StringComparison.OrdinalIgnoreCase))
                    return stats;

                if (foreground.Length == 0 && (best is null || stats.Fps > best.Fps))
                    best = stats;
            }

            return foreground.Length == 0 ? best : null;
        }
    }

    private static bool IsIgnored(string app) =>
        app.StartsWith("dwm", StringComparison.OrdinalIgnoreCase)
        || app.StartsWith("explorer", StringComparison.OrdinalIgnoreCase)
        || app.StartsWith("VGCOptimizer", StringComparison.OrdinalIgnoreCase)
        || app.StartsWith("PresentMon", StringComparison.OrdinalIgnoreCase)
        || app.StartsWith("<", StringComparison.Ordinal);

    // ------------------------------------------------------------------ instalar

    public sealed record InstallResult(bool Success, string Message);

    /// <summary>
    /// Descarga PresentMon (un solo .exe de ~1 MB) desde la página oficial de Intel en GitHub, comprueba que tiene la firma digital de Intel y lo deja
    /// en la carpeta de herramientas de la app. Si la descarga directa falla, prueba con winget. No instala nada en el sistema.
    /// </summary>
    public static async Task<InstallResult> InstallAsync(IProgress<string> status, CancellationToken ct)
    {
        Directory.CreateDirectory(ToolsFolder);
        var temp = Path.Combine(ToolsFolder, "PresentMon.download.exe");
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(90) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("VGC-Optimizer");

            status.Report("download");
            var url = await LatestUrlAsync(http, ct);
            await DownloadWithRetriesAsync(http, url, temp, ct);

            status.Report("verify");
            var script = $"$s = Get-AuthenticodeSignature -LiteralPath '{temp.Replace("'", "''")}'; ConvertTo-Json -InputObject ([pscustomobject]@{{ Status = [string]$s.Status; Subject = [string]$s.SignerCertificate.Subject }}) -Compress";
            var result = ProcessRunner.RunPowerShell(script, 60000);
            using var json = JsonDocument.Parse(result.StdOut.Trim());
            var signature = json.RootElement.GetProperty("Status").GetString();
            var subject = json.RootElement.GetProperty("Subject").GetString() ?? string.Empty;
            if (signature != "Valid" || !subject.Contains("Intel Corporation", StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(temp);
                return new InstallResult(false, $"signature:{signature}");
            }

            File.Move(temp, ExePath, overwrite: true);
            return new InstallResult(true, string.Empty);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or JsonException or UnauthorizedAccessException)
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { /* queda en la carpeta de herramientas */ }
            return new InstallResult(false, ex.Message);
        }
    }

    /// <summary>
    /// Usado por el asistente de instalación: toma un PresentMon ya descargado (y verificado por su SHA-256), comprueba otra vez que lleva la firma
    /// digital de Intel y lo deja en la carpeta de herramientas. Devuelve false si la firma no es válida.
    /// </summary>
    public static bool InstallFromFile(string source)
    {
        if (!File.Exists(source))
            return false;

        var script = $"$s = Get-AuthenticodeSignature -LiteralPath '{source.Replace("'", "''")}'; ConvertTo-Json -InputObject ([pscustomobject]@{{ Status = [string]$s.Status; Subject = [string]$s.SignerCertificate.Subject }}) -Compress";
        var result = ProcessRunner.RunPowerShell(script, 60000);
        using var json = JsonDocument.Parse(result.StdOut.Trim());
        var subject = json.RootElement.GetProperty("Subject").GetString() ?? string.Empty;
        if (json.RootElement.GetProperty("Status").GetString() != "Valid" || !subject.Contains("Intel Corporation", StringComparison.OrdinalIgnoreCase))
            return false;

        Directory.CreateDirectory(ToolsFolder);
        File.Copy(source, ExePath, overwrite: true);
        return true;
    }

    public static void Uninstall()
    {
        try
        {
            if (File.Exists(ExePath))
                File.Delete(ExePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // En uso: se borra al detener el overlay y volver a pulsar.
        }
    }

    private static async Task<string> LatestUrlAsync(HttpClient http, CancellationToken ct)
    {
        const string fallback = "https://github.com/GameTechDev/PresentMon/releases/download/v2.6.0/PresentMon-2.6.0-x64.exe";
        try
        {
            using var json = JsonDocument.Parse(await http.GetStringAsync("https://api.github.com/repos/GameTechDev/PresentMon/releases/latest", ct));
            foreach (var asset in json.RootElement.GetProperty("assets").EnumerateArray())
            {
                var name = asset.GetProperty("name").GetString() ?? string.Empty;
                if (name.EndsWith("x64.exe", StringComparison.OrdinalIgnoreCase) && name.StartsWith("PresentMon", StringComparison.OrdinalIgnoreCase))
                    return asset.GetProperty("browser_download_url").GetString() ?? fallback;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException)
        {
            // Sin acceso a la API: se usa la versión conocida.
        }

        return fallback;
    }

    /// <summary>GitHub a veces corta la conexión a la primera: se reintenta varias veces antes de rendirse.</summary>
    private static async Task DownloadWithRetriesAsync(HttpClient http, string url, string path, CancellationToken ct)
    {
        Exception? last = null;
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            try
            {
                await using var source = await http.GetStreamAsync(url, ct);
                await using var target = File.Create(path);
                await source.CopyToAsync(target, ct);
                return;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
            {
                last = ex;
                await Task.Delay(1500, ct);
            }
        }

        throw last ?? new HttpRequestException("download failed");
    }

    // ------------------------------------------------------------------ fotogramas de un programa

    /// <summary>Los últimos fotogramas de un programa (marca de tiempo y duración), en un buffer circular.</summary>
    private sealed class FrameRing
    {
        private const int Capacity = 8192;
        private readonly double[] _time = new double[Capacity];
        private readonly float[] _ms = new float[Capacity];
        private int _next;
        private int _count;

        public void Add(double time, double ms)
        {
            _time[_next] = time;
            _ms[_next] = (float)ms;
            _next = (_next + 1) % Capacity;
            _count = Math.Min(_count + 1, Capacity);
        }

        public FrameStats? Read(string app, double now)
        {
            if (_count == 0)
                return null;

            // FPS "ahora": fotogramas del último segundo.
            var recent = 0;
            double recentMs = 0;
            var window = new List<float>();
            for (var i = 0; i < _count; i++)
            {
                var index = (_next - 1 - i + Capacity) % Capacity;
                var age = now - _time[index];
                if (age > WindowSeconds)
                    break;

                window.Add(_ms[index]);
                if (age <= 1.0)
                {
                    recent++;
                    recentMs += _ms[index];
                }
            }

            // Sin fotogramas en el último segundo y medio, el programa ya no dibuja (minimizado, cargando, cerrado).
            var lastAge = now - _time[(_next - 1 + Capacity) % Capacity];
            if (recent < 2 || lastAge > 1.5)
                return null;

            var fps = recent / (recentMs / 1000.0);
            double? low = null;
            if (window.Count >= 100)
            {
                window.Sort();
                var worst = Math.Max(1, window.Count / 100);
                var average = window.Skip(window.Count - worst).Average();
                low = 1000.0 / average;
            }

            return new FrameStats(app, fps, recentMs / recent, low);
        }
    }

    // ------------------------------------------------------------------ que no quede ningún proceso suelto

    /// <summary>
    /// Un «job» de Windows con la opción «matar al cerrar»: si esta app se cierra (incluso de golpe), Windows termina también a PresentMon.
    /// Así no puede quedar ningún proceso suelto.
    /// </summary>
    private static class ChildJob
    {
        private static readonly IntPtr Job = Create();

        [StructLayout(LayoutKind.Sequential)]
        private struct BasicLimits
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters
        {
            public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ExtendedLimits
        {
            public BasicLimits Basic;
            public IoCounters Io;
            public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);
        [DllImport("kernel32.dll")] private static extern bool SetInformationJobObject(IntPtr job, int infoClass, ref ExtendedLimits info, int length);
        [DllImport("kernel32.dll")] private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

        private static IntPtr Create()
        {
            var job = CreateJobObject(IntPtr.Zero, null);
            var limits = new ExtendedLimits { Basic = { LimitFlags = 0x2000 } }; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf<ExtendedLimits>());
            return job;
        }

        public static void Add(Process process)
        {
            try
            {
                AssignProcessToJobObject(Job, process.Handle);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // Sin job se sigue deteniendo con Stop() al salir de la app.
            }
        }
    }
}
