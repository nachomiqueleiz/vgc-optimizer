using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using WinForge.Services;

namespace WinForge.Core.Diagnostics;

/// <summary>
/// Un «tirón»: un momento en que todo el sistema se quedó parado más de lo normal. Guarda cuánto duró, qué app tenías delante y los datos de
/// Windows de ese instante (DPC, interrupciones, disco, memoria) para poder decir qué lo provocó.
/// </summary>
public sealed record StutterEvent(
    DateTime Time,
    double DurationMs,
    string App,
    string Cause,
    string Disk,
    double DpcPercent,
    double InterruptPercent,
    double CpuPercent,
    double DiskBusyPercent,
    double DiskQueue,
    double AvailableMb,
    double PagesInPerSec,
    List<string> TopIo,
    List<string> TopCpu);

/// <summary>
/// Grabador de tirones. Un hilo de máxima prioridad que casi siempre duerme se despierta cada ~16 ms y mide cuánto tardó: si tardó mucho más,
/// es que el sistema entero estuvo parado (un driver, el disco, la memoria…). Otro hilo lee cada segundo los contadores de Windows y cada pocos
/// segundos una foto de lo que hace cada programa (CPU y lectura/escritura), así que cuando salta un tirón sabe quién estaba trabajando.
/// Consume muy poco: no gira en vacío ni usa el disco salvo para guardar el historial.
/// </summary>
public sealed class StutterRecorder : IDisposable
{
    private const int SleepMs = 16;
    private const int MaxEvents = 300;
    private const double IgnoreAboveMs = 20_000; // más que esto es suspensión/hibernación, no un tirón

    private readonly object _gate = new();
    private readonly List<StutterEvent> _events = new();
    private readonly List<(DateTime Time, double Duration, string App)> _pending = new();
    private readonly string _path = Path.Combine(SettingsService.DataDirectory, "stutters.json");
    private Thread? _watcher;
    private Thread? _sampler;
    private volatile bool _stop;
    private double _thresholdMs = 100;

    public StutterRecorder() => Load();

    /// <summary>Se dispara (desde un hilo de fondo) cada vez que se completa un tirón nuevo.</summary>
    public event Action<StutterEvent>? Recorded;

    public bool IsRunning => _watcher is { IsAlive: true };

    public IReadOnlyList<StutterEvent> Events
    {
        get
        {
            lock (_gate)
                return _events.ToList();
        }
    }

    public void Start(int thresholdMs)
    {
        _thresholdMs = Math.Max(30, thresholdMs);
        if (IsRunning)
            return;

        _stop = false;
        DisableEcoQos();
        _watcher = new Thread(WatchLoop) { IsBackground = true, Priority = ThreadPriority.Highest, Name = "VGC stutter watcher" };
        _sampler = new Thread(SampleLoop) { IsBackground = true, Priority = ThreadPriority.AboveNormal, Name = "VGC stutter sampler" };
        _watcher.Start();
        _sampler.Start();
    }

    public void Stop()
    {
        _stop = true;
        _watcher?.Join(1000);
        _sampler?.Join(3000);
        _watcher = null;
        _sampler = null;
    }

    public void Clear()
    {
        lock (_gate)
        {
            _events.Clear();
            _pending.Clear();
        }

        Save();
    }

    public void Dispose() => Stop();

    // ----------------------------------------------------------------- detección

    private void WatchLoop()
    {
        var frequency = (double)Stopwatch.Frequency;
        var last = Stopwatch.GetTimestamp();
        while (!_stop)
        {
            Thread.Sleep(SleepMs);
            var now = Stopwatch.GetTimestamp();
            var elapsed = (now - last) * 1000.0 / frequency;
            last = now;

            // Lo normal es tardar ~16 ms; si tardó mucho más, el sistema estuvo parado ese rato.
            if (elapsed > _thresholdMs && elapsed < IgnoreAboveMs)
            {
                var app = ForegroundApp();
                lock (_gate)
                    _pending.Add((DateTime.Now, elapsed - SleepMs, app));
            }
        }
    }

    // ----------------------------------------------------------------- evidencias

    private void SampleLoop()
    {
        using var dpc = TryCounter("Processor Information", "% DPC Time", "_Total");
        using var interrupt = TryCounter("Processor Information", "% Interrupt Time", "_Total");
        using var cpu = TryCounter("Processor Information", "% Processor Time", "_Total");
        using var available = TryCounter("Memory", "Available MBytes", null);
        using var pagesIn = TryCounter("Memory", "Pages Input/sec", null);
        var disks = DiskCounters();

        var baseline = ProcessSnapshot.Take();
        var baselineAt = Stopwatch.GetTimestamp();
        var tick = 0;
        while (!_stop)
        {
            // Dormir en trozos cortos para poder parar enseguida.
            for (var i = 0; i < 10 && !_stop; i++)
                Thread.Sleep(100);

            if (_stop)
                break;

            // Los contadores dan el promedio desde la lectura anterior: un tirón de esta última vuelta queda dentro de la medida.
            var d = Read(dpc);
            var irq = Read(interrupt);
            var c = Read(cpu);
            var ram = Read(available);
            var faults = Read(pagesIn);
            (string Name, double Busy, double Queue) worst = ("", 0, 0);
            foreach (var disk in disks)
            {
                var busy = Math.Min(100, Read(disk.Busy));
                var queue = Read(disk.Queue);
                if (busy >= worst.Busy)
                    worst = (disk.Name, busy, queue);
            }

            tick++;
            List<(DateTime Time, double Duration, string App)> pending;
            lock (_gate)
            {
                pending = _pending.ToList();
                _pending.Clear();
            }

            if (pending.Count > 0)
            {
                var snapshot = ProcessSnapshot.Take();
                var seconds = (Stopwatch.GetTimestamp() - baselineAt) / (double)Stopwatch.Frequency;
                var (topIo, topCpu) = ProcessSnapshot.Busiest(baseline, snapshot, seconds);
                foreach (var stall in pending)
                {
                    var cause = Classify(d, irq, c, worst.Busy, worst.Queue, ram, faults);
                    var item = new StutterEvent(stall.Time, Math.Round(stall.Duration), stall.App, cause, worst.Name, Round(d), Round(irq), Round(c),
                        Round(worst.Busy), Math.Round(worst.Queue, 1), Math.Round(ram), Round(faults), topIo, topCpu);
                    lock (_gate)
                    {
                        _events.Add(item);
                        if (_events.Count > MaxEvents)
                            _events.RemoveRange(0, _events.Count - MaxEvents);
                    }

                    Recorded?.Invoke(item);
                }

                Save();
                baseline = snapshot;
                baselineAt = Stopwatch.GetTimestamp();
            }
            else if (tick % 5 == 0)
            {
                baseline = ProcessSnapshot.Take();
                baselineAt = Stopwatch.GetTimestamp();
            }
        }
    }

    /// <summary>Qué fue lo más probable, con umbrales prudentes sobre el segundo en el que ocurrió el tirón.</summary>
    internal static string Classify(double dpc, double interrupt, double cpu, double diskBusy, double diskQueue, double availableMb, double pagesIn)
    {
        // «Pages Input/sec» también cuenta abrir programas, así que solo vale como señal si además queda poca RAM libre.
        if (availableMb < 600 || (pagesIn >= 1000 && availableMb < 2000))
            return "Memory";
        if (dpc >= 8 || interrupt >= 8)
            return "Dpc";
        if (diskBusy >= 80 || diskQueue >= 3)
            return "Disk";
        if (cpu >= 75)
            return "Cpu";
        return "Unknown";
    }

    private static double Round(double value) => Math.Round(value, 1);

    private static PerformanceCounter? TryCounter(string category, string counter, string? instance)
    {
        try
        {
            var item = instance is null ? new PerformanceCounter(category, counter) : new PerformanceCounter(category, counter, instance);
            item.NextValue();
            return item;
        }
        catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    private static double Read(PerformanceCounter? counter)
    {
        try
        {
            return counter?.NextValue() ?? 0;
        }
        catch (InvalidOperationException)
        {
            return 0;
        }
    }

    private static List<(string Name, PerformanceCounter? Busy, PerformanceCounter? Queue)> DiskCounters()
    {
        var list = new List<(string, PerformanceCounter?, PerformanceCounter?)>();
        try
        {
            foreach (var instance in new PerformanceCounterCategory("PhysicalDisk").GetInstanceNames().Where(n => n != "_Total"))
            {
                // El nombre viene como «1 C:»: se deja solo la letra de la unidad.
                var name = instance.Contains(' ') ? instance[(instance.IndexOf(' ') + 1)..] : instance;
                list.Add((name, TryCounter("PhysicalDisk", "% Disk Time", instance), TryCounter("PhysicalDisk", "Avg. Disk Queue Length", instance)));
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            // Sin contadores de disco: el tirón se registra igual, sin ese dato.
        }

        return list;
    }

    // ----------------------------------------------------------------- historial

    private void Load()
    {
        try
        {
            if (File.Exists(_path) && JsonSerializer.Deserialize<List<StutterEvent>>(File.ReadAllText(_path)) is { } saved)
                _events.AddRange(saved.TakeLast(MaxEvents));
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // Historial ilegible: se empieza de cero.
        }
    }

    private void Save()
    {
        try
        {
            List<StutterEvent> copy;
            lock (_gate)
                copy = _events.ToList();

            Directory.CreateDirectory(SettingsService.DataDirectory);
            var temp = _path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(copy));
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Sin poder guardar, el historial vive solo mientras la app está abierta.
        }
    }

    // ----------------------------------------------------------------- Windows

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    private static string ForegroundApp()
    {
        try
        {
            var window = GetForegroundWindow();
            if (window == IntPtr.Zero || GetWindowThreadProcessId(window, out var pid) == 0)
                return string.Empty;

            using var process = Process.GetProcessById((int)pid);
            return process.ProcessName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return string.Empty;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerThrottlingState
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessInformation(IntPtr process, int informationClass, ref PowerThrottlingState state, int size);

    /// <summary>Windows 11 puede «frenar» (modo eficiencia) a las apps que no se ven; esto avisa de que esta no debe frenarse para que la medida sea fiable.</summary>
    private static void DisableEcoQos()
    {
        var state = new PowerThrottlingState { Version = 1, ControlMask = 1, StateMask = 0 };
        SetProcessInformation(Process.GetCurrentProcess().Handle, 4, ref state, Marshal.SizeOf<PowerThrottlingState>());
    }
}

/// <summary>Foto de lo que hace cada programa (tiempo de CPU y bytes leídos/escritos), con una sola llamada al sistema.</summary>
internal sealed class ProcessSnapshot
{
    private readonly Dictionary<int, (string Name, long CpuTicks, long IoBytes)> _items = new();

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(int informationClass, IntPtr buffer, int length, out int returned);

    private const int SystemProcessInformation = 5;
    private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);

    public static ProcessSnapshot Take()
    {
        var snapshot = new ProcessSnapshot();
        var size = 1 << 20;
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            int status;
            while ((status = NtQuerySystemInformation(SystemProcessInformation, buffer, size, out var needed)) == StatusInfoLengthMismatch)
            {
                size = Math.Max(size * 2, needed + (1 << 16));
                buffer = Marshal.ReAllocHGlobal(buffer, size);
            }

            if (status != 0)
                return snapshot;

            var offset = 0;
            while (true)
            {
                var entry = buffer + offset;
                var next = Marshal.ReadInt32(entry, 0);
                var user = Marshal.ReadInt64(entry, 40);
                var kernel = Marshal.ReadInt64(entry, 48);
                var nameLength = Marshal.ReadInt16(entry, 56);
                var namePointer = Marshal.ReadIntPtr(entry, 64);
                var pid = (int)Marshal.ReadIntPtr(entry, 80);
                var io = Marshal.ReadInt64(entry, 232) + Marshal.ReadInt64(entry, 240);
                var name = nameLength > 0 && namePointer != IntPtr.Zero ? Marshal.PtrToStringUni(namePointer, nameLength / 2) ?? string.Empty : "Inactivo";
                snapshot._items[pid] = (name, user + kernel, io);
                if (next == 0)
                    break;

                offset += next;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }

        return snapshot;
    }

    /// <summary>Los programas que más leyeron/escribieron y los que más CPU gastaron entre dos fotos.</summary>
    public static (List<string> Io, List<string> Cpu) Busiest(ProcessSnapshot before, ProcessSnapshot after, double seconds)
    {
        seconds = Math.Max(seconds, 0.5);
        var cores = Environment.ProcessorCount;
        // Varios procesos con el mismo nombre (Edge, Discord…) se suman en una sola línea.
        var ioByName = new Dictionary<string, double>();
        var cpuByName = new Dictionary<string, double>();
        foreach (var (pid, now) in after._items)
        {
            if (pid == 0 || !before._items.TryGetValue(pid, out var then) || then.Name != now.Name)
                continue;

            ioByName[now.Name] = ioByName.GetValueOrDefault(now.Name) + (now.IoBytes - then.IoBytes) / seconds;

            // Un tick son 100 ns; el porcentaje es sobre el total de la CPU (todos los núcleos).
            cpuByName[now.Name] = cpuByName.GetValueOrDefault(now.Name) + (now.CpuTicks - then.CpuTicks) / 1e7 / seconds / cores * 100;
        }

        var io = ioByName.Where(x => x.Value >= 1024 * 1024).Select(x => (Name: x.Key, PerSecond: x.Value)).ToList();
        var cpu = cpuByName.Where(x => x.Value >= 3).Select(x => (Name: x.Key, Percent: x.Value)).ToList();

        return (
            io.OrderByDescending(x => x.PerSecond).Take(3).Select(x => $"{x.Name} ({x.PerSecond / (1024 * 1024):0.#} MB/s)").ToList(),
            cpu.OrderByDescending(x => x.Percent).Take(3).Select(x => $"{x.Name} ({x.Percent:0} %)").ToList());
    }
}
