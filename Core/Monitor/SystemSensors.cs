using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using WinForge.Core.Common;
using WinForge.Core.Memory;

namespace WinForge.Core.Monitor;

/// <summary>Una lectura de todos los sensores. Los valores null no están disponibles en este equipo.</summary>
public sealed record MonitorSample(
    double CpuPercent,
    double[] CorePercents,
    double InterruptPercent,
    double RamPercent,
    ulong RamUsedBytes,
    ulong RamTotalBytes,
    double? DiskPercent,
    double NetDownBytesPerSecond,
    double NetUpBytesPerSecond,
    GpuSample? Gpu);

public sealed record GpuSample(string Name, double? UsagePercent, double? TemperatureC, double? VramUsedMb, double? VramTotalMb, double? PowerWatts);

/// <summary>
/// Lecturas reales: CPU por núcleo y tiempo en interrupciones (NtQuerySystemInformation), RAM (GlobalMemoryStatusEx),
/// disco y motor 3D de la GPU (contadores de rendimiento de Windows), red (estadísticas del adaptador) y, si hay una
/// NVIDIA, temperatura/consumo/VRAM con nvidia-smi. Pensado para llamarse una vez por segundo desde un hilo de fondo.
/// </summary>
public sealed class SystemSensors : IDisposable
{
    private const int SystemProcessorPerformanceInformation = 8;
    private const int EntrySize = 48; // 5 × ULONGLONG (Idle, Kernel, User, Dpc, Interrupt) + ULONG + relleno

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(int infoClass, IntPtr buffer, int length, out int returnLength);

    private readonly int _cores = Math.Min(Environment.ProcessorCount, 64);
    private readonly long[] _lastIdle;
    private readonly long[] _lastTotal;
    private readonly long[] _lastInterrupt;
    private bool _primed;

    private long _lastNetTimestamp;
    private long _lastNetIn;
    private long _lastNetOut;

    private PerformanceCounter? _disk;
    private bool _diskFailed;

    private readonly Dictionary<string, PerformanceCounter> _gpuCounters = new();
    private PerformanceCounter? _vram;
    private bool _gpuFailed;
    private int _gpuRefresh;

    private readonly string? _nvidiaSmi = FindNvidiaSmi();
    private GpuSample? _nvidia;
    private int _nvidiaTick;

    public SystemSensors()
    {
        _lastIdle = new long[_cores];
        _lastTotal = new long[_cores];
        _lastInterrupt = new long[_cores];
    }

    public bool HasNvidia => _nvidiaSmi is not null;

    public MonitorSample Sample()
    {
        var (cpu, perCore, interrupt) = ReadCpu();
        var memory = MemoryCleaner.GetSnapshot();
        var (down, up) = ReadNetwork();

        return new MonitorSample(
            cpu, perCore, interrupt,
            memory.UsedPercent, memory.UsedBytes, memory.TotalBytes,
            ReadDisk(), down, up, ReadGpu());
    }

    // ------------------------------------------------------------------- CPU

    private (double Total, double[] PerCore, double Interrupt) ReadCpu()
    {
        var size = _cores * EntrySize;
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (NtQuerySystemInformation(SystemProcessorPerformanceInformation, buffer, size, out _) < 0)
                return (0, new double[_cores], 0);

            var perCore = new double[_cores];
            long sumBusy = 0, sumTotal = 0, sumInterrupt = 0;

            for (var i = 0; i < _cores; i++)
            {
                var offset = i * EntrySize;
                var idle = Marshal.ReadInt64(buffer, offset);
                var kernel = Marshal.ReadInt64(buffer, offset + 8);   // incluye idle, DPC e interrupciones
                var user = Marshal.ReadInt64(buffer, offset + 16);
                var dpc = Marshal.ReadInt64(buffer, offset + 24);
                var interrupt = Marshal.ReadInt64(buffer, offset + 32);

                var total = kernel + user;
                var interruptTime = dpc + interrupt;

                if (_primed)
                {
                    var totalDelta = total - _lastTotal[i];
                    var idleDelta = idle - _lastIdle[i];
                    var interruptDelta = interruptTime - _lastInterrupt[i];

                    if (totalDelta > 0)
                    {
                        perCore[i] = Math.Clamp((totalDelta - idleDelta) * 100.0 / totalDelta, 0, 100);
                        sumBusy += totalDelta - idleDelta;
                        sumTotal += totalDelta;
                        sumInterrupt += interruptDelta;
                    }
                }

                _lastIdle[i] = idle;
                _lastTotal[i] = total;
                _lastInterrupt[i] = interruptTime;
            }

            _primed = true;
            return sumTotal == 0
                ? (0, perCore, 0)
                : (Math.Clamp(sumBusy * 100.0 / sumTotal, 0, 100), perCore, Math.Clamp(sumInterrupt * 100.0 / sumTotal, 0, 100));
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    // ------------------------------------------------------------------ disco

    private double? ReadDisk()
    {
        if (_diskFailed)
            return null;

        try
        {
            _disk ??= new PerformanceCounter("PhysicalDisk", "% Disk Time", "_Total", readOnly: true);
            return Math.Clamp(_disk.NextValue(), 0, 100);
        }
        catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            _diskFailed = true; // contadores de rendimiento desactivados o dañados en este equipo
            return null;
        }
    }

    // ------------------------------------------------------------------- red

    private (double Down, double Up) ReadNetwork()
    {
        long received = 0, sent = 0;
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up
                || adapter.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
            {
                continue;
            }

            try
            {
                var stats = adapter.GetIPv4Statistics();
                received += stats.BytesReceived;
                sent += stats.BytesSent;
            }
            catch (NetworkInformationException)
            {
                // Adaptador sin estadísticas IPv4.
            }
        }

        var now = Stopwatch.GetTimestamp();
        double down = 0, up = 0;
        if (_lastNetTimestamp != 0)
        {
            var seconds = (now - _lastNetTimestamp) / (double)Stopwatch.Frequency;
            if (seconds > 0)
            {
                down = Math.Max(0, (received - _lastNetIn) / seconds);
                up = Math.Max(0, (sent - _lastNetOut) / seconds);
            }
        }

        _lastNetTimestamp = now;
        _lastNetIn = received;
        _lastNetOut = sent;
        return (down, up);
    }

    // ------------------------------------------------------------------- GPU

    private GpuSample? ReadGpu()
    {
        var generic = ReadGpuCounters();

        if (_nvidiaSmi is not null)
        {
            // nvidia-smi tarda un poco: se consulta una vez cada 2 muestras y se reutiliza el resultado.
            if (_nvidiaTick++ % 2 == 0)
                _nvidia = QueryNvidia(_nvidiaSmi);

            if (_nvidia is not null)
                return _nvidia with { UsagePercent = _nvidia.UsagePercent ?? generic?.UsagePercent };
        }

        return generic;
    }

    /// <summary>Uso del motor 3D y VRAM de cualquier GPU (NVIDIA, AMD, Intel) mediante los contadores "GPU Engine" de Windows.</summary>
    private GpuSample? ReadGpuCounters()
    {
        if (_gpuFailed)
            return null;

        try
        {
            if (_gpuRefresh++ % 10 == 0)
                RefreshGpuInstances();

            if (_gpuCounters.Count == 0)
                return null;

            double usage = 0;
            foreach (var counter in _gpuCounters.Values)
            {
                try
                {
                    usage += counter.NextValue();
                }
                catch (InvalidOperationException)
                {
                    // El proceso de esa instancia terminó: se limpia en el siguiente refresco.
                }
            }

            double? vramUsed = null;
            if (_vram is not null)
            {
                try
                {
                    vramUsed = _vram.NextValue() / (1024.0 * 1024.0);
                }
                catch (InvalidOperationException)
                {
                    _vram = null;
                }
            }

            return new GpuSample("GPU", Math.Clamp(usage, 0, 100), null, vramUsed, null, null);
        }
        catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            _gpuFailed = true;
            return null;
        }
    }

    private void RefreshGpuInstances()
    {
        var category = new PerformanceCounterCategory("GPU Engine");
        var instances = category.GetInstanceNames().Where(name => name.EndsWith("engtype_3D", StringComparison.OrdinalIgnoreCase)).ToHashSet();

        foreach (var stale in _gpuCounters.Keys.Where(name => !instances.Contains(name)).ToList())
        {
            _gpuCounters[stale].Dispose();
            _gpuCounters.Remove(stale);
        }

        foreach (var name in instances.Where(name => !_gpuCounters.ContainsKey(name)))
        {
            try
            {
                _gpuCounters[name] = new PerformanceCounter("GPU Engine", "Utilization Percentage", name, readOnly: true);
            }
            catch (InvalidOperationException)
            {
                // La instancia desapareció entre la enumeración y la creación.
            }
        }

        if (_vram is null)
        {
            try
            {
                var adapters = new PerformanceCounterCategory("GPU Adapter Memory").GetInstanceNames();
                if (adapters.Length > 0)
                    _vram = new PerformanceCounter("GPU Adapter Memory", "Dedicated Usage", adapters[0], readOnly: true);
            }
            catch (InvalidOperationException)
            {
                // Sin contador de VRAM: simplemente no se muestra.
            }
        }
    }

    private static string? FindNvidiaSmi()
    {
        var candidates = new[]
        {
            Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"NVIDIA Corporation\NVSMI\nvidia-smi.exe"),
        };

        return candidates.FirstOrDefault(File.Exists);
    }

    private static GpuSample? QueryNvidia(string exe)
    {
        try
        {
            var result = ProcessRunner.Run(exe, new[]
            {
                "--query-gpu=name,temperature.gpu,utilization.gpu,memory.used,memory.total,power.draw",
                "--format=csv,noheader,nounits",
            }, 5000);

            if (!result.Success)
                return null;

            var parts = result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries)[0].Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length < 6)
                return null;

            static double? Parse(string text) =>
                double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null;

            return new GpuSample(parts[0], Parse(parts[2]), Parse(parts[1]), Parse(parts[3]), Parse(parts[4]), Parse(parts[5]));
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IndexOutOfRangeException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        _disk?.Dispose();
        _vram?.Dispose();
        foreach (var counter in _gpuCounters.Values)
            counter.Dispose();

        _gpuCounters.Clear();
    }
}
