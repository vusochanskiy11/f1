using System.Globalization;
using F1Compare.Core;

namespace F1Compare.Web;

public static class Svg
{
    public static string ViewBox(IEnumerable<Pt> points, double margin)
    {
        var (min, max) = LayoutGeometry.Bounds(points);
        return string.Create(CultureInfo.InvariantCulture,
            $"{min.X - margin:0.#} {min.Y - margin:0.#} {max.X - min.X + 2 * margin:0.#} {max.Y - min.Y + 2 * margin:0.#}");
    }

    /// <summary>Evenly spaced round values from zero up to the maximum, about four of them.</summary>
    public static IReadOnlyList<long> Ticks(long max)
    {
        double step = Math.Pow(10, Math.Floor(Math.Log10(Math.Max(max, 1))));
        foreach (var factor in (double[])[0.1, 0.2, 0.25, 0.5, 1, 2])
        {
            if (max / (step * factor) > 5) continue;
            step = Math.Max(step * factor, 1);
            break;
        }
        return Enumerable.Range(0, (int)(max / step) + 1).Select(i => (long)(i * step)).ToList();
    }
}
