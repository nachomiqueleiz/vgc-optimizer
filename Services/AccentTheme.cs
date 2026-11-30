using System.Windows;
using System.Windows.Media;

namespace WinForge.Services;

/// <summary>Un color de acento elegible en Ajustes: el principal, uno claro (textos y detalles), el de «pasar el ratón» y el de «pulsar».</summary>
public sealed record AccentPreset(string Key, string AccentHex, string SoftHex, string HoverHex, string PressedHex)
{
    public Color Accent => Parse(AccentHex);
    public Color Soft => Parse(SoftHex);
    public Color Hover => Parse(HoverHex);
    public Color Pressed => Parse(PressedHex);

    private static Color Parse(string hex) => (Color)ColorConverter.ConvertFromString(hex);
}

/// <summary>
/// Cambia el color de acento de toda la app EN VIVO: los pinceles del tema son objetos compartidos, así que basta con cambiarles el color
/// y todas las pantallas (botones, selección, enlaces, barras) lo reflejan al instante. Las transparencias se calculan a partir del acento.
/// </summary>
public static class AccentTheme
{
    public static IReadOnlyList<AccentPreset> Presets { get; } = new AccentPreset[]
    {
        new("Violet", "#7C3AED", "#A78BFA", "#8B5CF6", "#6D28D9"),
        new("Blue", "#2563EB", "#93C5FD", "#3B82F6", "#1D4ED8"),
        new("Cyan", "#0891B2", "#67E8F9", "#06B6D4", "#0E7490"),
        new("Green", "#059669", "#6EE7B7", "#10B981", "#047857"),
        new("Orange", "#EA580C", "#FDBA74", "#F97316", "#C2410C"),
        new("Red", "#DC2626", "#FCA5A5", "#EF4444", "#B91C1C"),
        new("Pink", "#DB2777", "#F9A8D4", "#EC4899", "#BE185D"),
    };

    public static AccentPreset Find(string? key) =>
        Presets.FirstOrDefault(p => p.Key.Equals(key, StringComparison.OrdinalIgnoreCase)) ?? Presets[0];

    public static void Apply(string? key)
    {
        var app = Application.Current;
        if (app is null)
            return;

        var preset = Find(key);
        Set(app, "Brush.Accent", preset.Accent);
        Set(app, "Brush.AccentSoft", preset.Soft);
        Set(app, "Brush.AccentHover", preset.Hover);
        Set(app, "Brush.AccentPressed", preset.Pressed);
        Set(app, "Brush.AccentTint08", WithAlpha(preset.Accent, 0x14));
        Set(app, "Brush.AccentTint10", WithAlpha(preset.Accent, 0x1A));
        Set(app, "Brush.AccentTint20", WithAlpha(preset.Accent, 0x33));
        Set(app, "Brush.AccentBorder", WithAlpha(preset.Accent, 0x55));
        app.Resources["Color.Accent"] = preset.Accent;
        app.Resources["Color.AccentSoft"] = preset.Soft;
    }

    private static Color WithAlpha(Color color, byte alpha) => Color.FromArgb(alpha, color.R, color.G, color.B);

    private static void Set(Application app, string key, Color color)
    {
        if (app.TryFindResource(key) is SolidColorBrush { IsFrozen: false } brush)
            brush.Color = color;
        else
            app.Resources[key] = new SolidColorBrush(color); // pincel congelado: se sustituye (lo ven las referencias dinámicas)
    }
}
