namespace Parallel.Core.Files.Treemap;

public readonly record struct RectD(double X, double Y, double Width, double Height)
{
    public double Area => Width * Height;
    public double Right => X + Width;
    public double Bottom => Y + Height;
    public bool Contains(double px, double py) => px >= X && py >= Y && px < Right && py < Bottom;
}

/// <summary>
/// Squarified treemap layout (Bruls, Huizing, van Wijk). Produces rectangles whose areas are
/// proportional to the weights while keeping aspect ratios close to 1.
/// </summary>
public static class SquarifiedTreemap
{
    /// <returns>One rectangle per weight, in the same order as <paramref name="weights"/>.
    /// Non-positive weights get an empty rectangle.</returns>
    public static RectD[] Layout(IReadOnlyList<double> weights, RectD bounds)
    {
        var result = new RectD[weights.Count];
        if (weights.Count == 0 || bounds.Width <= 0 || bounds.Height <= 0) return result;

        var order = Enumerable.Range(0, weights.Count)
            .Where(i => weights[i] > 0)
            .OrderByDescending(i => weights[i])
            .ToArray();
        double total = 0;
        foreach (var i in order) total += weights[i];
        if (total <= 0) return result;

        double scale = bounds.Area / total;
        var areas = new double[order.Length];
        for (int k = 0; k < order.Length; k++) areas[k] = weights[order[k]] * scale;

        var rect = bounds;
        int start = 0;
        while (start < areas.Length)
        {
            double side = Math.Min(rect.Width, rect.Height);
            if (side <= 0) break;

            int end = start;
            double rowSum = 0, best = double.MaxValue;
            while (end < areas.Length)
            {
                double sum = rowSum + areas[end];
                double worst = Worst(areas[start], areas[end], sum, side);
                if (end > start && worst > best) break;
                best = worst;
                rowSum = sum;
                end++;
            }

            bool lastRow = end == areas.Length;
            if (rect.Width >= rect.Height)
            {
                // Lay the row out as a column on the left edge.
                double width = lastRow ? rect.Width : Math.Min(rect.Width, rowSum / rect.Height);
                double y = rect.Y;
                for (int k = start; k < end; k++)
                {
                    double h = k == end - 1 ? rect.Bottom - y : areas[k] / width;
                    result[order[k]] = new RectD(rect.X, y, width, Math.Max(0, h));
                    y += h;
                }
                rect = new RectD(rect.X + width, rect.Y, Math.Max(0, rect.Width - width), rect.Height);
            }
            else
            {
                // Lay the row out along the top edge.
                double height = lastRow ? rect.Height : Math.Min(rect.Height, rowSum / rect.Width);
                double x = rect.X;
                for (int k = start; k < end; k++)
                {
                    double w = k == end - 1 ? rect.Right - x : areas[k] / height;
                    result[order[k]] = new RectD(x, rect.Y, Math.Max(0, w), height);
                    x += w;
                }
                rect = new RectD(rect.X, rect.Y + height, rect.Width, Math.Max(0, rect.Height - height));
            }

            start = end;
        }

        return result;
    }

    private static double Worst(double maxArea, double minArea, double sum, double side)
    {
        double s2 = sum * sum, w2 = side * side;
        return Math.Max(w2 * maxArea / s2, s2 / (w2 * minArea));
    }
}
