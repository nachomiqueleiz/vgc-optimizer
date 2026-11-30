using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace WinForge.Core.Platform;

/// <summary>Prioridad, afinidad de CPU, modo eficiencia y suspensión de procesos (API de Windows, sin intermediarios).</summary>
public static class ProcessControl
{
    private const uint ProcessSetInformation = 0x0200;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint ProcessSuspendResume = 0x0800;

    private const uint IdlePriorityClass = 0x40;
    private const uint BelowNormalPriorityClass = 0x4000;
    private const uint NormalPriorityClass = 0x20;
    private const uint AboveNormalPriorityClass = 0x8000;
    private const uint HighPriorityClass = 0x80;

    private const int ProcessPowerThrottling = 4;
    private const uint ThrottlingExecutionSpeed = 0x1;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetPriorityClass(IntPtr process);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetPriorityClass(IntPtr process, uint priorityClass);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessAffinityMask(IntPtr process, out UIntPtr processMask, out UIntPtr systemMask);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessAffinityMask(IntPtr process, UIntPtr mask);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessInformation(IntPtr process, int informationClass, ref PowerThrottlingState info, int size);

    [DllImport("ntdll.dll")]
    private static extern int NtSuspendProcess(IntPtr process);

    [DllImport("ntdll.dll")]
    private static extern int NtResumeProcess(IntPtr process);

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerThrottlingState
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    // ---------------------------------------------------------------- prioridad

    /// <summary>Prioridad actual del proceso, o null si no se puede leer (proceso protegido o ya cerrado).</summary>
    public static ProcessPriorityClass? GetPriority(int pid)
    {
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle == IntPtr.Zero)
            return null;

        try
        {
            return GetPriorityClass(handle) switch
            {
                IdlePriorityClass => ProcessPriorityClass.Idle,
                BelowNormalPriorityClass => ProcessPriorityClass.BelowNormal,
                NormalPriorityClass => ProcessPriorityClass.Normal,
                AboveNormalPriorityClass => ProcessPriorityClass.AboveNormal,
                HighPriorityClass => ProcessPriorityClass.High,
                0x100 => ProcessPriorityClass.RealTime,
                _ => null,
            };
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    public static bool TrySetPriority(int pid, ProcessPriorityClass priority)
    {
        var flag = priority switch
        {
            ProcessPriorityClass.Idle => IdlePriorityClass,
            ProcessPriorityClass.BelowNormal => BelowNormalPriorityClass,
            ProcessPriorityClass.Normal => NormalPriorityClass,
            ProcessPriorityClass.AboveNormal => AboveNormalPriorityClass,
            ProcessPriorityClass.High => HighPriorityClass,
            _ => 0u, // nunca se usa Tiempo real: puede bloquear el sistema
        };

        if (flag == 0)
            return false;

        var handle = OpenProcess(ProcessSetInformation | ProcessQueryLimitedInformation, false, pid);
        if (handle == IntPtr.Zero)
            return false;

        try
        {
            return SetPriorityClass(handle, flag);
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    // ----------------------------------------------------------------- afinidad

    /// <summary>Afinidad actual (máscara de núcleos lógicos del grupo 0) o 0 si no se puede leer.</summary>
    public static ulong GetAffinity(int pid)
    {
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle == IntPtr.Zero)
            return 0;

        try
        {
            return GetProcessAffinityMask(handle, out var process, out _) ? process.ToUInt64() : 0;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    /// <summary>Limita el proceso a los núcleos de la máscara (se recorta a los que existen). Devuelve false si no se pudo.</summary>
    public static bool TrySetAffinity(int pid, ulong mask)
    {
        var handle = OpenProcess(ProcessSetInformation | ProcessQueryLimitedInformation, false, pid);
        if (handle == IntPtr.Zero)
            return false;

        try
        {
            if (!GetProcessAffinityMask(handle, out _, out var system))
                return false;

            var allowed = mask & system.ToUInt64();
            return allowed != 0 && SetProcessAffinityMask(handle, new UIntPtr(allowed));
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    // ----------------------------------------------------------- modo eficiencia

    /// <summary>
    /// Modo eficiencia (EcoQoS): Windows ejecuta el proceso con la mínima frecuencia/energía, preferentemente en núcleos eficientes.
    /// enabled = false devuelve el control al sistema (no fuerza lo contrario).
    /// </summary>
    public static bool TrySetEfficiencyMode(int pid, bool enabled)
    {
        var handle = OpenProcess(ProcessSetInformation | ProcessQueryLimitedInformation, false, pid);
        if (handle == IntPtr.Zero)
            return false;

        try
        {
            var state = new PowerThrottlingState
            {
                Version = 1,
                ControlMask = enabled ? ThrottlingExecutionSpeed : 0, // máscara 0 = "lo gestiona el sistema"
                StateMask = enabled ? ThrottlingExecutionSpeed : 0,
            };

            return SetProcessInformation(handle, ProcessPowerThrottling, ref state, Marshal.SizeOf<PowerThrottlingState>());
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    // ---------------------------------------------------------------- suspender

    public static bool TrySuspend(int pid) => Suspend(pid, resume: false);

    public static bool TryResume(int pid) => Suspend(pid, resume: true);

    private static bool Suspend(int pid, bool resume)
    {
        var handle = OpenProcess(ProcessSuspendResume, false, pid);
        if (handle == IntPtr.Zero)
            return false;

        try
        {
            return (resume ? NtResumeProcess(handle) : NtSuspendProcess(handle)) >= 0;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    // ------------------------------------------------------------------ nombres

    /// <summary>Nombre de proceso sin ".exe" (como lo ve Process.ProcessName). Cadena vacía si ya no existe.</summary>
    public static string SafeName(Process process)
    {
        try
        {
            return process.ProcessName;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            return string.Empty;
        }
    }

    public static string NormalizeName(string name)
    {
        var clean = name.Trim();
        return clean.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? clean[..^4] : clean;
    }
}

/// <summary>Una fila de la lista de procesos.</summary>
public sealed record ProcInfo(int Pid, string Name, double CpuPercent, long WorkingSetBytes, ProcessPriorityClass? Priority);

/// <summary>CPU por proceso: se calcula como diferencia de TotalProcessorTime entre dos muestras, repartida entre todos los núcleos.</summary>
public sealed class ProcessSampler
{
    private readonly Dictionary<int, (TimeSpan Cpu, long Timestamp)> _previous = new();

    public List<ProcInfo> Sample()
    {
        var now = Stopwatch.GetTimestamp();
        var cores = Environment.ProcessorCount;
        var result = new List<ProcInfo>();
        var seen = new HashSet<int>();

        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    var pid = process.Id;
                    if (pid == 0)
                        continue;

                    var cpu = process.TotalProcessorTime;
                    var working = process.WorkingSet64;
                    seen.Add(pid);

                    var percent = 0.0;
                    if (_previous.TryGetValue(pid, out var before))
                    {
                        var seconds = (now - before.Timestamp) / (double)Stopwatch.Frequency;
                        if (seconds > 0.2)
                            percent = Math.Clamp((cpu - before.Cpu).TotalSeconds / seconds / cores * 100.0, 0, 100);
                    }

                    _previous[pid] = (cpu, now);
                    result.Add(new ProcInfo(pid, process.ProcessName, percent, working, ProcessControl.GetPriority(pid)));
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
                {
                    // Proceso protegido o terminado mientras se leía: se omite.
                }
            }
        }

        foreach (var gone in _previous.Keys.Where(pid => !seen.Contains(pid)).ToList())
            _previous.Remove(gone);

        return result;
    }
}

/// <summary>Topología real de la CPU (GetLogicalProcessorInformationEx): núcleos de rendimiento/eficiencia y SMT.</summary>
public static class CpuTopology
{
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLogicalProcessorInformationEx(int relationship, IntPtr buffer, ref int length);

    private const int RelationProcessorCore = 0;

    private sealed record Core(ulong Mask, byte EfficiencyClass);

    private static readonly Lazy<List<Core>> Cores = new(ReadCores);

    public static int LogicalProcessors => Math.Min(Environment.ProcessorCount, 64);

    /// <summary>true en CPUs híbridas (por ejemplo Intel 12.ª gen o superior con núcleos P y E).</summary>
    public static bool IsHybrid => Cores.Value.Select(c => c.EfficiencyClass).Distinct().Count() > 1;

    /// <summary>true si hay SMT / Hyper-Threading (algún núcleo con más de un hilo).</summary>
    public static bool HasSmt => Cores.Value.Any(c => ulong.PopCount(c.Mask) > 1);

    /// <summary>Hilos de los núcleos de mayor rendimiento (en CPUs no híbridas, todos).</summary>
    public static ulong PerformanceCoresMask
    {
        get
        {
            var cores = Cores.Value;
            if (cores.Count == 0)
                return AllMask;

            var best = cores.Max(c => c.EfficiencyClass);
            return cores.Where(c => c.EfficiencyClass == best).Aggregate(0UL, (mask, c) => mask | c.Mask);
        }
    }

    /// <summary>Hilos de los núcleos eficientes (0 si la CPU no es híbrida).</summary>
    public static ulong EfficiencyCoresMask
    {
        get
        {
            var cores = Cores.Value;
            if (!IsHybrid)
                return 0;

            var worst = cores.Min(c => c.EfficiencyClass);
            return cores.Where(c => c.EfficiencyClass == worst).Aggregate(0UL, (mask, c) => mask | c.Mask);
        }
    }

    /// <summary>Un solo hilo por núcleo físico (evita compartir núcleo con el hilo SMT).</summary>
    public static ulong OneThreadPerCoreMask
    {
        get
        {
            var cores = Cores.Value;
            if (cores.Count == 0)
                return AllMask;

            return cores.Aggregate(0UL, (mask, c) => mask | (c.Mask & (~c.Mask + 1))); // bit más bajo de cada núcleo
        }
    }

    public static ulong AllMask => LogicalProcessors >= 64 ? ulong.MaxValue : (1UL << LogicalProcessors) - 1;

    public static ulong FirstHalfMask => AllMask & ((1UL << Math.Max(1, LogicalProcessors / 2)) - 1);

    public static ulong SecondHalfMask => AllMask & ~FirstHalfMask;

    /// <summary>Convierte una máscara en texto legible: 0-7,10,12-15.</summary>
    public static string MaskToText(ulong mask)
    {
        if (mask == 0)
            return string.Empty;

        var parts = new List<string>();
        var bit = 0;
        while (bit < 64)
        {
            if ((mask & (1UL << bit)) == 0)
            {
                bit++;
                continue;
            }

            var start = bit;
            while (bit < 64 && (mask & (1UL << bit)) != 0)
                bit++;

            parts.Add(bit - 1 == start ? $"{start}" : $"{start}-{bit - 1}");
        }

        return string.Join(",", parts);
    }

    /// <summary>Interpreta "0-3,6,8-9" como máscara; null si el texto no es válido o pide núcleos que no existen.</summary>
    public static ulong? TextToMask(string text)
    {
        ulong mask = 0;
        foreach (var part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var range = part.Split('-', StringSplitOptions.TrimEntries);
            if (range.Length is < 1 or > 2 || !int.TryParse(range[0], out var from))
                return null;

            var to = from;
            if (range.Length == 2 && !int.TryParse(range[1], out to))
                return null;

            if (from < 0 || to < from || to >= LogicalProcessors)
                return null;

            for (var cpu = from; cpu <= to; cpu++)
                mask |= 1UL << cpu;
        }

        return mask == 0 ? null : mask;
    }

    private static List<Core> ReadCores()
    {
        var cores = new List<Core>();
        var length = 0;
        GetLogicalProcessorInformationEx(RelationProcessorCore, IntPtr.Zero, ref length);
        if (length <= 0)
            return cores;

        var buffer = Marshal.AllocHGlobal(length);
        try
        {
            if (!GetLogicalProcessorInformationEx(RelationProcessorCore, buffer, ref length))
                return cores;

            // SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX: Relationship(4) Size(4) y después PROCESSOR_RELATIONSHIP:
            // Flags(1) EfficiencyClass(1) Reserved(20) GroupCount(2) y GROUP_AFFINITY { Mask(8) Group(2) Reserved(6) }.
            var offset = 0;
            while (offset < length)
            {
                var relationship = Marshal.ReadInt32(buffer, offset);
                var size = Marshal.ReadInt32(buffer, offset + 4);
                if (size <= 0)
                    break;

                if (relationship == RelationProcessorCore)
                {
                    var efficiency = Marshal.ReadByte(buffer, offset + 9);
                    var groupCount = Marshal.ReadInt16(buffer, offset + 30);
                    if (groupCount >= 1)
                    {
                        var mask = (ulong)Marshal.ReadInt64(buffer, offset + 32);
                        var group = Marshal.ReadInt16(buffer, offset + 40);
                        if (group == 0)
                            cores.Add(new Core(mask, efficiency));
                    }
                }

                offset += size;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }

        return cores;
    }
}
