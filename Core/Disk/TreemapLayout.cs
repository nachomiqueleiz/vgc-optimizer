namespace WinForge.Core.Disk;

public readonly record struct TreemapRect(double X, double Y, double Width, double Height, int Index);

/// <summary>Algoritmo "squarified treemap": reparte un rectángulo entre tamaños (de mayor a menor) procurando casillas casi cuadradas.</summary>
public static class TreemapLayout
{
    public static List<TreemapRect> Layout(IReadOnlyList<double> sizes, double width, double height)
    {
        var result = new List<TreemapRect>(sizes.Count);
        var total = sizes.Sum();
        if (total <= 0 || width <= 0 || height <= 0)
            return result;

        var areas = sizes.Select(s => s / total * width * height).ToArray();
        double x = 0, y = 0, w = width, h = height;
        var i = 0;

        while (i < areas.Length)
        {
            var side = Math.Min(w, h);
            var start = i;
            double sum = 0;
            var best = double.MaxValue;

            // Se añaden casillas a la fila mientras su peor proporción no empeore.
            while (i < areas.Length)
            {
                var candidateSum = sum + areas[i];
                var worst = Worst(areas[start], areas[i], candidateSum, side);
                if (i > start && worst > best)
                    break;

                best = worst;
                sum = candidateSum;
                i++;
            }

            if (w >= h)
            {
                // Columna a la izquierda: las casillas se apilan en vertical.
                var stripWidth = sum / h;
                var offset = y;
                for (var k = start; k < i; k++)
                {
                    var cellHeight = areas[k] / stripWidth;
                    result.Add(new TreemapRect(x, offset, stripWidth, cellHeight, k));
                    offset += cellHeight;
                }

                x += stripWidth;
                w -= stripWidth;
            }
            else
            {
                // Fila arriba: las casillas van una junto a otra.
                var stripHeight = sum / w;
                var offset = x;
                for (var k = start; k < i; k++)
                {
                    var cellWidth = areas[k] / stripHeight;
                    result.Add(new TreemapRect(offset, y, cellWidth, stripHeight, k));
                    offset += cellWidth;
                }

                y += stripHeight;
                h -= stripHeight;
            }
        }

        return result;
    }

    /// <summary>Peor proporción de la fila (la mayor casilla es la primera y la menor la última porque vienen ordenadas).</summary>
    private static double Worst(double largest, double smallest, double sum, double side)
    {
        var squared = side * side;
        return Math.Max(squared * largest / (sum * sum), sum * sum / (squared * Math.Max(smallest, 1e-9)));
    }
}
