using System.Windows;
using System.Windows.Media;

namespace WinForge.Views;

/// <summary>
/// Gráfica de área apilada en tiempo real (eje Y fijo 0–100 %). Dibuja <see cref="StandbySeries"/> (uso + caché, detrás)
/// y <see cref="UsedSeries"/> (uso real, delante). El valor más reciente queda a la derecha.
/// </summary>
public sealed class MemoryHistoryChart : FrameworkElement
{
    public const int MaxSamples = 60;

    public static readonly DependencyProperty UsedSeriesProperty = DependencyProperty.Register(
        nameof(UsedSeries), typeof(IReadOnlyList<double>), typeof(MemoryHistoryChart),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StandbySeriesProperty = DependencyProperty.Register(
        nameof(StandbySeries), typeof(IReadOnlyList<double>), typeof(MemoryHistoryChart),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly Brush UsedFill = Freeze(new SolidColorBrush(Color.FromArgb(0xC0, 0x7C, 0x3A, 0xED)));
    private static readonly Brush StandbyFill = Freeze(new SolidColorBrush(Color.FromArgb(0x70, 0xA7, 0x8B, 0xFA)));
    private static readonly Pen UsedLine = FreezePen(new Pen(new SolidColorBrush(Color.FromRgb(0xA7, 0x8B, 0xFA)), 1.5));
    private static readonly Pen GridPen = FreezePen(new Pen(new SolidColorBrush(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF)), 1));
    private static readonly Brush Background = Freeze(new SolidColorBrush(Color.FromRgb(0x0F, 0x10, 0x17)));

    public IReadOnlyList<double>? UsedSeries
    {
        get => (IReadOnlyList<double>?)GetValue(UsedSeriesProperty);
        set => SetValue(UsedSeriesProperty, value);
    }

    public IReadOnlyList<double>? StandbySeries
    {
        get => (IReadOnlyList<double>?)GetValue(StandbySeriesProperty);
        set => SetValue(StandbySeriesProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        double width = ActualWidth, height = ActualHeight;
        if (width < 2 || height < 2)
            return;

        dc.DrawRoundedRectangle(Background, null, new Rect(0, 0, width, height), 8, 8);

        foreach (var fraction in new[] { 0.25, 0.5, 0.75 })
        {
            var y = Math.Round(height * fraction) + 0.5;
            dc.DrawLine(GridPen, new Point(0, y), new Point(width, y));
        }

        DrawArea(dc, StandbySeries, StandbyFill, null, width, height);
        DrawArea(dc, UsedSeries, UsedFill, UsedLine, width, height);
    }

    private static void DrawArea(DrawingContext dc, IReadOnlyList<double>? series, Brush fill, Pen? line, double width, double height)
    {
        if (series is null || series.Count < 2)
            return;

        var step = width / (MaxSamples - 1);
        var count = series.Count;
        var firstX = width - (count - 1) * step;

        var area = new StreamGeometry();
        using (var context = area.Open())
        {
            context.BeginFigure(new Point(firstX, height), isFilled: true, isClosed: true);
            for (var i = 0; i < count; i++)
                context.LineTo(new Point(firstX + i * step, YFor(series[i], height)), true, false);
            context.LineTo(new Point(width, height), true, false);
        }

        area.Freeze();
        dc.DrawGeometry(fill, null, area);

        if (line is null)
            return;

        var stroke = new StreamGeometry();
        using (var context = stroke.Open())
        {
            context.BeginFigure(new Point(firstX, YFor(series[0], height)), isFilled: false, isClosed: false);
            for (var i = 1; i < count; i++)
                context.LineTo(new Point(firstX + i * step, YFor(series[i], height)), true, false);
        }

        stroke.Freeze();
        dc.DrawGeometry(null, line, stroke);
    }

    private static double YFor(double percent, double height) => height - Math.Clamp(percent, 0, 100) / 100.0 * height;

    private static Brush Freeze(SolidColorBrush brush)
    {
        brush.Freeze();
        return brush;
    }

    private static Pen FreezePen(Pen pen)
    {
        pen.Brush.Freeze();
        pen.Freeze();
        return pen;
    }
}
