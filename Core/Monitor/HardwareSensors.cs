using System.IO;
using LibreHardwareMonitor.Hardware;
using WinForge.Core.Common;

namespace WinForge.Core.Monitor;

public enum HardwareKind
{
    Cpu,
    Gpu,
    Memory,
    Motherboard,
    Storage,
    Battery,
    Network,
    Other,
}

public enum SensorKind
{
    Temperature,
    Load,
    Clock,
    Power,
    Fan,
    Voltage,
    Current,
    DataGb,
    DataMb,
    Throughput,
    Control,
    Factor,
    Level,
    Other,
}

/// <param name="Advanced">Sensores de detalle (motores internos de la GPU, tensiones por núcleo…): se ocultan salvo que se pidan todos.</param>
public sealed record SensorInfo(string Name, SensorKind Kind, bool Advanced);

public sealed record HardwareInfo(string Name, HardwareKind Kind, IReadOnlyList<SensorInfo> Sensors, int FirstIndex);

public readonly record struct SensorValue(double? Value, double? Min, double? Max);

/// <summary>
/// Sensores reales de todo el equipo con LibreHardwareMonitor: temperaturas, frecuencias, consumo, ventiladores, tensiones y
/// carga de CPU, GPU (AMD, NVIDIA, Intel), memoria, placa base, discos y batería. La GPU y los discos se leen sin controlador; las
/// temperaturas y el consumo de la CPU necesitan el controlador de sensores PawnIO (firmado) y permisos de administrador.
/// Todas las llamadas se hacen desde un único hilo a la vez (la librería no es segura entre hilos).
/// </summary>
public sealed class HardwareSensors : IDisposable
{
    private Computer? _computer;
    private readonly List<IHardware> _hardware = new();
    private readonly List<ISensor> _sensors = new();

    public bool IsOpen => _computer is not null;
    public IReadOnlyList<HardwareInfo> Hardware { get; private set; } = Array.Empty<HardwareInfo>();

    /// <summary>true si hay CPU pero no da temperaturas ni consumo (falta el controlador PawnIO o el procesador no es compatible).</summary>
    public bool CpuSensorsMissing { get; private set; }

    /// <summary>El controlador de sensores PawnIO está instalado en Windows.</summary>
    public static bool PawnIoInstalled =>
        RegistryAccess.SubKeyNames(Microsoft.Win32.RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Services")
            .Contains("PawnIO", StringComparer.OrdinalIgnoreCase)
        || RegistryAccess.SubKeyNames(Microsoft.Win32.RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall")
            .Contains("PawnIO", StringComparer.OrdinalIgnoreCase);

    public void Open()
    {
        Close();

        var computer = new Computer
        {
            IsCpuEnabled = true,
            IsGpuEnabled = true,
            IsMemoryEnabled = true,
            IsMotherboardEnabled = true,
            IsStorageEnabled = true,
            IsBatteryEnabled = true,
            IsControllerEnabled = true,
            IsNetworkEnabled = false, // la red ya tiene su propia vista
            IsPsuEnabled = false,
        };

        computer.Open();
        _computer = computer;

        _hardware.Clear();
        foreach (var hardware in computer.Hardware)
            Collect(hardware);

        // Dos lecturas seguidas: la primera deja los contadores "en marcha" y la segunda ya da valores reales.
        UpdateHardware();
        Thread.Sleep(250);
        UpdateHardware();

        Build();
    }

    private void Collect(IHardware hardware)
    {
        _hardware.Add(hardware);
        foreach (var sub in hardware.SubHardware)
            Collect(sub);
    }

    private void UpdateHardware()
    {
        foreach (var hardware in _hardware)
        {
            try
            {
                hardware.Update();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // Un sensor que falla no debe tumbar al resto.
            }
        }
    }

    private void Build()
    {
        _sensors.Clear();
        var groups = new List<HardwareInfo>();
        CpuSensorsMissing = false;

        foreach (var hardware in _hardware)
        {
            var kind = MapHardware(hardware.HardwareType);
            var visible = hardware.Sensors.Where(s => s.Value is not null && !float.IsNaN(s.Value.Value)).ToList();

            if (kind == HardwareKind.Cpu)
            {
                // Sin el controlador, la CPU devuelve ceros y tensiones inventadas: se muestra solo la carga (que sí es real).
                var hasTemperature = visible.Any(s => s.SensorType == SensorType.Temperature && s.Value > 0);
                if (!hasTemperature)
                {
                    CpuSensorsMissing = true;
                    visible = visible.Where(s => s.SensorType == SensorType.Load).ToList();
                }
            }

            if (visible.Count == 0)
                continue;

            var first = _sensors.Count;
            var infos = new List<SensorInfo>();
            foreach (var sensor in visible)
            {
                var sensorKind = MapSensor(sensor.SensorType);
                infos.Add(new SensorInfo(sensor.Name, sensorKind, IsAdvanced(sensor.Name, sensor.SensorType, sensorKind)));
                _sensors.Add(sensor);
            }

            groups.Add(new HardwareInfo(hardware.Name, kind, infos, first));
        }

        Hardware = groups
            .OrderBy(g => (int)g.Kind)
            .ThenBy(g => g.FirstIndex)
            .ToList();
    }

    /// <summary>Lee todos los sensores (en el mismo orden que <see cref="Hardware"/> → FirstIndex + posición).</summary>
    public SensorValue[] Update()
    {
        if (_computer is null)
            return Array.Empty<SensorValue>();

        UpdateHardware();

        var values = new SensorValue[_sensors.Count];
        for (var i = 0; i < _sensors.Count; i++)
        {
            var sensor = _sensors[i];
            values[i] = new SensorValue(Clean(sensor.Value), Clean(sensor.Min), Clean(sensor.Max));
        }

        return values;
    }

    private static double? Clean(float? value) => value is { } v && !float.IsNaN(v) && !float.IsInfinity(v) ? v : null;

    public void Close()
    {
        try
        {
            _computer?.Close();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            // Ya estaba cerrado.
        }

        _computer = null;
        _hardware.Clear();
        _sensors.Clear();
        Hardware = Array.Empty<HardwareInfo>();
    }

    public void Dispose() => Close();

    // ------------------------------------------------------------ clasificación

    private static HardwareKind MapHardware(HardwareType type) => type switch
    {
        HardwareType.Cpu => HardwareKind.Cpu,
        HardwareType.GpuAmd or HardwareType.GpuNvidia or HardwareType.GpuIntel => HardwareKind.Gpu,
        HardwareType.Memory => HardwareKind.Memory,
        HardwareType.Motherboard or HardwareType.SuperIO or HardwareType.EmbeddedController or HardwareType.Cooler => HardwareKind.Motherboard,
        HardwareType.Storage => HardwareKind.Storage,
        HardwareType.Battery => HardwareKind.Battery,
        HardwareType.Network => HardwareKind.Network,
        _ => HardwareKind.Other,
    };

    private static SensorKind MapSensor(SensorType type) => type switch
    {
        SensorType.Temperature => SensorKind.Temperature,
        SensorType.Load => SensorKind.Load,
        SensorType.Clock => SensorKind.Clock,
        SensorType.Power => SensorKind.Power,
        SensorType.Fan => SensorKind.Fan,
        SensorType.Voltage => SensorKind.Voltage,
        SensorType.Current => SensorKind.Current,
        SensorType.Data => SensorKind.DataGb,
        SensorType.SmallData => SensorKind.DataMb,
        SensorType.Throughput => SensorKind.Throughput,
        SensorType.Control => SensorKind.Control,
        SensorType.Factor => SensorKind.Factor,
        SensorType.Level => SensorKind.Level,
        _ => SensorKind.Other,
    };

    private static bool IsAdvanced(string name, SensorType type, SensorKind kind)
    {
        if (kind is SensorKind.Factor or SensorKind.Control)
            return true;

        // Motores internos de la GPU (Direct3D): solo se deja el 3D, que es lo que importa al jugar.
        if (name.StartsWith("D3D ", StringComparison.OrdinalIgnoreCase) && !name.Equals("D3D 3D", StringComparison.OrdinalIgnoreCase))
            return true;

        // Detalle por núcleo que sobra en la vista normal (la media y el total ya salen).
        if (type == SensorType.Voltage && name.Contains("VID", StringComparison.OrdinalIgnoreCase))
            return true;

        return name.Contains("(Effective)", StringComparison.OrdinalIgnoreCase)
               || name.Contains("(SMU)", StringComparison.OrdinalIgnoreCase);
    }
}
