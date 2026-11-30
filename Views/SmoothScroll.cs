using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;

namespace WinForge.Views;

/// <summary>Desplazamiento animado (con aceleración y frenada suaves) de un ScrollViewer hasta un elemento.</summary>
public static class SmoothScroll
{
    public static readonly DependencyProperty VerticalOffsetProperty = DependencyProperty.RegisterAttached(
        "VerticalOffset", typeof(double), typeof(SmoothScroll), new PropertyMetadata(0.0, OnVerticalOffsetChanged));

    public static double GetVerticalOffset(DependencyObject element) => (double)element.GetValue(VerticalOffsetProperty);

    public static void SetVerticalOffset(DependencyObject element, double value) => element.SetValue(VerticalOffsetProperty, value);

    private static void OnVerticalOffsetChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ScrollViewer viewer)
            viewer.ScrollToVerticalOffset((double)e.NewValue);
    }

    /// <summary>Lleva el elemento a la parte superior de la vista, dejando <paramref name="margin"/> píxeles de aire.</summary>
    public static void ScrollTo(ScrollViewer viewer, FrameworkElement target, double margin = 16, int milliseconds = 550)
    {
        if (viewer.Content is not UIElement content)
            return;

        viewer.UpdateLayout();
        var position = target.TranslatePoint(new Point(0, 0), content);
        var destination = Math.Clamp(position.Y - margin, 0, viewer.ScrollableHeight);

        // El valor adjunto parte de la posición actual para que la animación sea continua.
        SetVerticalOffset(viewer, viewer.VerticalOffset);
        var animation = new DoubleAnimation(viewer.VerticalOffset, destination, TimeSpan.FromMilliseconds(milliseconds))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut },
        };

        viewer.BeginAnimation(VerticalOffsetProperty, animation);
    }
}
