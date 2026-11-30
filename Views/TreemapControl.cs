using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using WinForge.Core.Disk;

namespace WinForge.Views;

/// <summary>
/// Una casilla del mapa: lo que se dibuja y lo que se devuelve al hacer clic. Las carpetas pueden traer sus propios
/// elementos (<see cref="Children"/>) para dibujarlos dentro, como hacen TreeSize y WinDirStat.
/// </summary>
public sealed record TreemapTile(string Label, string SizeText, long Size, Color Color, object? Tag, string Tooltip, IReadOnlyList<TreemapTile>? Children = null);

/// <summary>
/// Mapa de espacio: cada rectángulo es una carpeta o archivo y su área es proporcional a su tamaño.
/// Clic en una casilla = <see cref="ClickCommand"/> con el objeto de la casilla como parámetro.
/// </summary>
public sealed class TreemapControl : FrameworkElement
{
    public static readonly DependencyProperty TilesProperty = DependencyProperty.Register(
        nameof(Tiles), typeof(IReadOnlyList<TreemapTile>), typeof(TreemapControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, (d, _) => ((TreemapControl)d).Invalidate()));

    public static readonly DependencyProperty ClickCommandProperty = DependencyProperty.Register(
        nameof(ClickCommand), typeof(ICommand), typeof(TreemapControl), new PropertyMetadata(null));

    private sealed record Cell(Rect Rect, TreemapTile Tile, bool HasChildren);

    private const int MaxDepth = 1; // un nivel de carpetas dibujado dentro de otro

    private List<Cell> _cells = new();
    private Size _layoutSize = Size.Empty;
    private int _hover = -1;

    public IReadOnlyList<TreemapTile>? Tiles
    {
        get => (IReadOnlyList<TreemapTile>?)GetValue(TilesProperty);
        set => SetValue(TilesProperty, value);
    }

    public ICommand? ClickCommand
    {
        get => (ICommand?)GetValue(ClickCommandProperty);
        set => SetValue(ClickCommandProperty, value);
    }

    private void Invalidate()
    {
        _layoutSize = Size.Empty;
        _hover = -1;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double width = ActualWidth, height = ActualHeight;
        dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(0x0F, 0x10, 0x17)), null, new Rect(0, 0, width, height), 8, 8);

        var tiles = Tiles;
        if (tiles is null || tiles.Count == 0 || width < 4 || height < 4)
            return;

        EnsureLayout(tiles, width, height);
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var typeface = new Typeface("Segoe UI");
        var bold = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

        for (var i = 0; i < _cells.Count; i++)
        {
            var cell = _cells[i];
            var rect = new Rect(cell.Rect.X + 1, cell.Rect.Y + 1, Math.Max(0, cell.Rect.Width - 2), Math.Max(0, cell.Rect.Height - 2));
            if (rect.Width < 2 || rect.Height < 2)
                continue;

            // Las carpetas con contenido dibujado dentro se pintan más oscuras: el color vivo queda para lo que contienen.
            var color = cell.HasChildren ? Darken(cell.Tile.Color) : cell.Tile.Color;
            if (i == _hover)
                color = Lighten(color);

            dc.DrawRoundedRectangle(new SolidColorBrush(color), i == _hover ? new Pen(Brushes.White, 1.5) : null, rect, 3, 3);

            if (cell.HasChildren)
            {
                // Cabecera de la carpeta (nombre y tamaño) y el contenido va debajo.
                var title = new FormattedText($"{cell.Tile.Label}  ·  {cell.Tile.SizeText}", CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, bold, 12, Brushes.White, dpi)
                {
                    MaxTextWidth = Math.Max(10, rect.Width - 8),
                    MaxTextHeight = 16,
                    Trimming = TextTrimming.CharacterEllipsis,
                };
                dc.DrawText(title, new Point(rect.X + 5, rect.Y + 2));
            }
            else if (rect.Width > 60 && rect.Height > 30)
            {
                var name = new FormattedText(cell.Tile.Label, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, typeface, 12, Brushes.White, dpi)
                {
                    MaxTextWidth = rect.Width - 8,
                    MaxTextHeight = 16,
                    Trimming = TextTrimming.CharacterEllipsis,
                };
                dc.DrawText(name, new Point(rect.X + 5, rect.Y + 4));

                if (rect.Height > 48)
                {
                    var size = new FormattedText(cell.Tile.SizeText, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, typeface, 11,
                        new SolidColorBrush(Color.FromArgb(0xCC, 255, 255, 255)), dpi) { MaxTextWidth = rect.Width - 8, MaxTextHeight = 14 };
                    dc.DrawText(size, new Point(rect.X + 5, rect.Y + 21));
                }
            }
        }
    }

    private void EnsureLayout(IReadOnlyList<TreemapTile> tiles, double width, double height)
    {
        var size = new Size(width, height);
        if (size == _layoutSize)
            return;

        var cells = new List<Cell>();
        BuildCells(tiles, new Rect(0, 0, width, height), 0, cells);
        _cells = cells;
        _layoutSize = size;
    }

    private static void BuildCells(IReadOnlyList<TreemapTile> tiles, Rect bounds, int depth, List<Cell> cells)
    {
        var layout = TreemapLayout.Layout(tiles.Select(t => (double)t.Size).ToList(), bounds.Width, bounds.Height);
        foreach (var item in layout)
        {
            var tile = tiles[item.Index];
            var rect = new Rect(bounds.X + item.X, bounds.Y + item.Y, item.Width, item.Height);
            var hasChildren = depth < MaxDepth && tile.Children is { Count: > 0 } && rect.Width > 90 && rect.Height > 56;

            cells.Add(new Cell(rect, tile, hasChildren));

            if (hasChildren)
            {
                var inner = new Rect(rect.X + 3, rect.Y + 20, rect.Width - 6, rect.Height - 23);
                if (inner.Width > 12 && inner.Height > 12)
                    BuildCells(tile.Children!, inner, depth + 1, cells);
            }
        }
    }

    /// <summary>La casilla más profunda bajo el cursor (los hijos se añaden después que su carpeta, así que se busca desde el final).</summary>
    private int HitTest(Point point)
    {
        for (var i = _cells.Count - 1; i >= 0; i--)
        {
            var rect = _cells[i].Rect;
            if (point.X >= rect.X && point.X < rect.Right && point.Y >= rect.Y && point.Y < rect.Bottom)
                return i;
        }

        return -1;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var index = HitTest(e.GetPosition(this));
        if (index == _hover)
            return;

        _hover = index;
        ToolTip = index >= 0 ? _cells[index].Tile.Tooltip : null;
        Cursor = index >= 0 ? Cursors.Hand : Cursors.Arrow;
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _hover = -1;
        ToolTip = null;
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        var index = HitTest(e.GetPosition(this));
        if (index >= 0)
        {
            var tag = _cells[index].Tile.Tag;
            if (ClickCommand?.CanExecute(tag) == true)
                ClickCommand.Execute(tag);
        }
    }

    private static Color Lighten(Color color) =>
        Color.FromRgb((byte)Math.Min(255, color.R + 40), (byte)Math.Min(255, color.G + 40), (byte)Math.Min(255, color.B + 40));

    private static Color Darken(Color color) =>
        Color.FromRgb((byte)(color.R * 0.42), (byte)(color.G * 0.42), (byte)(color.B * 0.48));
}
