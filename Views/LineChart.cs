using System.Windows;
using System.Windows.Media;

namespace WinForge.Views;

/// <summary>
/// Gráfico de línea con área en tiempo real. Maximum = 0 escala solo al mayor valor visible; el más reciente queda a la derecha.
/// </summary>
public sealed class LineChart : FrameworkElement
{
    public const int MaxSamples = 60;

    public static readonly DependencyProperty ValuesProperty = DependencyProperty.Register(
        nameof(Values), typeof(IReadOnlyList<double>), typeof(LineChart),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(
        nameof(Maximum), typeof(double), typeof(LineChart),
        new FrameworkPropertyMetadata(100.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty LineBrushProperty = DependencyProperty.Register(
        nameof(LineBrush), typeof(Brush), typeof(LineChart),
        new FrameworkPropertyMetadata(new SolidColorBrush(Color.FromRgb(0xA7, 0x8B, 0xFA)), FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly Brush BackgroundBrush = Frozen(new SolidColorBrush(Color.FromRgb(0x0F, 0x10, 0x17)));
    private static readonly Pen GridPen = FrozenPen(new Pen(new SolidColorBrush(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF)), 1));

    public IReadOnlyList<double>? Values
    {
        get => (IReadOnlyList<double>?)GetValue(ValuesProperty);
        set => SetValue(ValuesProperty, value);
    }

    /// <summary>Valor que ocupa toda la altura; 0 = automático.</summary>
    public double Maximum
    {
        get => (double)GetValue(MaximumProperty);
        set => SetValue(MaximumProperty, value);
    }

    public Brush LineBrush
    {
        get => (Brush)GetValue(LineBrushProperty);
        set => SetValue(LineBrushProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        double width = ActualWidth, height = ActualHeight;
        if (width < 2 || height < 2)
            return;

        dc.DrawRoundedRectangle(BackgroundBrush, null, new Rect(0, 0, width, height), 6, 6);
        foreach (var fraction in new[] { 0.5 })
        {
            var y = Math.Round(height * fraction) + 0.5;
            dc.DrawLine(GridPen, new Point(0, y), new Point(width, y));
        }

        var values = Values;
        if (values is null || values.Count < 2)
            return;

        var max = Maximum > 0 ? Maximum : Math.Max(1e-9, values.Max() * 1.15);
        var step = width / (MaxSamples - 1);
        var count = values.Count;
        var firstX = width - (count - 1) * step;

        double Y(double value) => height - Math.Clamp(value / max, 0, 1) * (height - 2) - 1;

        var area = new StreamGeometry();
        using (var context = area.Open())
        {
            context.BeginFigure(new Point(firstX, height), isFilled: true, isClosed: true);
            for (var i = 0; i < count; i++)
                context.LineTo(new Point(firstX + i * step, Y(values[i])), true, false);
            context.LineTo(new Point(width, height), true, false);
        }

        area.Freeze();

        var color = (LineBrush as SolidColorBrush)?.Color ?? Colors.MediumPurple;
        var fill = new SolidColorBrush(Color.FromArgb(0x55, color.R, color.G, color.B));
        fill.Freeze();
        dc.DrawGeometry(fill, null, area);

        var line = new StreamGeometry();
        using (var context = line.Open())
        {
            context.BeginFigure(new Point(firstX, Y(values[0])), isFilled: false, isClosed: false);
            for (var i = 1; i < count; i++)
                context.LineTo(new Point(firstX + i * step, Y(values[i])), true, false);
        }

        line.Freeze();
        var pen = new Pen(LineBrush, 1.6);
        pen.Freeze();
        dc.DrawGeometry(null, pen, line);
    }

    private static Brush Frozen(SolidColorBrush brush)
    {
        brush.Freeze();
        return brush;
    }

    private static Pen FrozenPen(Pen pen)
    {
        pen.Brush.Freeze();
        pen.Freeze();
        return pen;
    }
}
