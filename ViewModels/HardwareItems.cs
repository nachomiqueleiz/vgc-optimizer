using System.Collections.ObjectModel;
using System.Windows.Media;
using WinForge.Core.Common;
using WinForge.Core.Monitor;

namespace WinForge.ViewModels;

internal static class SensorFormat
{
    private static readonly Brush Normal = Frozen(Color.FromRgb(0xE6, 0xE6, 0xEA));
    private static readonly Brush Good = Frozen(Color.FromRgb(0x34, 0xD3, 0x99));
    private static readonly Brush Warn = Frozen(Color.FromRgb(0xF5, 0xA5, 0x24));
    private static readonly Brush Bad = Frozen(Color.FromRgb(0xF8, 0x71, 0x71));

    private static Brush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    public static string Format(SensorKind kind, double value) => kind switch
    {
        SensorKind.Temperature => $"{value:0.#} °C",
        SensorKind.Load or SensorKind.Level or SensorKind.Control => $"{value:0.#} %",
        SensorKind.Clock => $"{value:0} MHz",
        SensorKind.Power => $"{value:0.#} W",
        SensorKind.Fan => $"{value:0} RPM",
        SensorKind.Voltage => $"{value:0.000} V",
        SensorKind.Current => $"{value:0.##} A",
        SensorKind.DataGb => $"{value:0.#} GB",
        SensorKind.DataMb => value >= 1024 ? $"{value / 1024:0.0} GB" : $"{value:0} MB",
        SensorKind.Throughput => value >= 1024 * 1024 ? $"{value / (1024 * 1024):0.0} MB/s" : $"{value / 1024:0} KB/s",
        _ => $"{value:0.##}",
    };

    /// <summary>Color según lo caliente que esté: verde hasta 70 °C, ámbar hasta 85 °C y rojo por encima.</summary>
    public static Brush ForTemperature(double celsius) => celsius < 70 ? Good : celsius < 85 ? Warn : Bad;

    public static Brush For(SensorKind kind, double? value) =>
        kind == SensorKind.Temperature && value is { } v ? ForTemperature(v) : Normal;
}

/// <summary>Una fila de la tabla de sensores: nombre, valor actual, mínimo y máximo desde que se abrió.</summary>
public sealed class SensorItem : LocalizedObject
{
    private string _value = "…";
    private string _min = "…";
    private string _max = "…";
    private Brush _brush = SensorFormat.For(SensorKind.Other, null);
    private bool _visible;

    public SensorItem(SensorInfo info, bool showAdvanced)
    {
        Info = info;
        _visible = !info.Advanced || showAdvanced;
    }

    public SensorInfo Info { get; }
    public string Name => Info.Name;
    public string ValueText { get => _value; private set => SetProperty(ref _value, value); }
    public string MinText { get => _min; private set => SetProperty(ref _min, value); }
    public string MaxText { get => _max; private set => SetProperty(ref _max, value); }
    public Brush ValueBrush { get => _brush; private set => SetProperty(ref _brush, value); }
    public bool IsVisible { get => _visible; set => SetProperty(ref _visible, value); }

    public void Update(SensorValue reading)
    {
        ValueText = reading.Value is { } v ? SensorFormat.Format(Info.Kind, v) : "—";
        MinText = reading.Min is { } min ? SensorFormat.Format(Info.Kind, min) : "—";
        MaxText = reading.Max is { } max ? SensorFormat.Format(Info.Kind, max) : "—";
        ValueBrush = SensorFormat.For(Info.Kind, reading.Value);
    }
}

/// <summary>Sensores de un mismo tipo dentro de un componente (todas las temperaturas de la GPU, todos los ventiladores…).</summary>
public sealed class SensorSection : LocalizedObject
{
    private bool _visible;

    public SensorSection(SensorKind kind, IEnumerable<SensorItem> items)
    {
        Kind = kind;
        foreach (var item in items)
            Items.Add(item);
    }

    public SensorKind Kind { get; }
    public ObservableCollection<SensorItem> Items { get; } = new();
    public string Title => T($"Mon.Sensor.{Kind}");
    public bool IsVisible { get => _visible; private set => SetProperty(ref _visible, value); }

    public void RefreshVisibility() => IsVisible = Items.Any(i => i.IsVisible);
}

/// <summary>Un componente (CPU, GPU, disco…) con todos sus sensores agrupados por tipo.</summary>
public sealed class HardwareGroupItem : LocalizedObject
{
    public HardwareGroupItem(HardwareInfo info, IEnumerable<SensorSection> sections)
    {
        Info = info;
        foreach (var section in sections)
            Sections.Add(section);
    }

    public HardwareInfo Info { get; }
    public string Name => Info.Name;
    public ObservableCollection<SensorSection> Sections { get; } = new();
    public string KindLabel => T($"Mon.Hw.{Info.Kind}");

    public string Glyph => Info.Kind switch
    {
        HardwareKind.Cpu => "",
        HardwareKind.Gpu => "",
        HardwareKind.Memory => "",
        HardwareKind.Storage => "",
        HardwareKind.Battery => "",
        _ => "",
    };
}

/// <summary>Cuadro destacado de la parte de arriba (temperatura de la CPU, consumo de la GPU…).</summary>
public sealed class StatTile : LocalizedObject
{
    private string _value = "…";
    private Brush _brush = SensorFormat.For(SensorKind.Other, null);

    public StatTile(string labelKey, SensorKind kind, int? sensorIndex)
    {
        LabelKey = labelKey;
        Kind = kind;
        SensorIndex = sensorIndex;
    }

    public string LabelKey { get; }
    public SensorKind Kind { get; }
    public int? SensorIndex { get; }
    public string Label => T(LabelKey);
    public string ValueText { get => _value; private set => SetProperty(ref _value, value); }
    public Brush ValueBrush { get => _brush; private set => SetProperty(ref _brush, value); }

    /// <summary>Último valor numérico (para las gráficas de temperatura).</summary>
    public double? Current { get; private set; }

    public void Update(SensorValue[] values)
    {
        if (SensorIndex is not { } index || index >= values.Length || values[index].Value is not { } v)
        {
            Current = null;
            ValueText = "—";
            ValueBrush = SensorFormat.For(SensorKind.Other, null);
            return;
        }

        Current = v;
        ValueText = SensorFormat.Format(Kind, v);
        ValueBrush = SensorFormat.For(Kind, v);
    }
}
