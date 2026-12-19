using System.Globalization;
using System.Text.RegularExpressions;
using F1Compare.Core;

namespace F1Game.Core.Track;

/// <summary>
/// Turns a layout drawing into one closed outline. A figure-of-eight (Suzuka, the old Monza with
/// the banking) is drawn as two closed loops that touch at the crossover; they are joined there
/// into one lap that crosses itself.
/// </summary>
public static partial class Outline
{
    [GeneratedRegex("(?=[Mm])")]
    private static partial Regex SubpathStart();

    public static IReadOnlyList<Pt> Sample(string path, int count)
    {
        var parts = SubpathStart().Split(path.Trim()).Where(p => p.Trim().Length > 0).ToList();
        if (parts.Count < 2) return LayoutGeometry.Sample(path, count);

        var loops = parts.Select(p => Open(LayoutGeometry.Sample(p, count))).ToList();
        // The drawing starts at the start line; keep it there after joining.
        var startLine = loops[0][0];
        loops = loops.OrderByDescending(Perimeter).ToList();
        var joined = loops[0];
        var size = Math.Sqrt(Pt.Dist2(LayoutGeometry.Bounds(joined).Min, LayoutGeometry.Bounds(joined).Max));
        foreach (var loop in loops.Skip(1))
        {
            // A second loop that does not touch the first is not part of the lap (a pit lane, a detail).
            var (ia, ib, d) = Closest(joined, loop);
            if (d > size * 0.02) continue;
            joined = Splice(joined, ia, loop, ib);
        }
        var first = Enumerable.Range(0, joined.Count).MinBy(i => Pt.Dist2(joined[i], startLine));
        joined = Rotate(joined, first);
        var d2 = "M" + string.Join("L", joined.Select(p => string.Create(CultureInfo.InvariantCulture, $"{p.X:R} {p.Y:R}"))) + "Z";
        return LayoutGeometry.Sample(d2, count);
    }

    private static List<Pt> Open(IReadOnlyList<Pt> loop)
    {
        var list = loop.ToList();
        while (list.Count > 3 && Pt.Dist2(list[0], list[^1]) < 1e-6) list.RemoveAt(list.Count - 1);
        return list;
    }

    private static double Perimeter(List<Pt> p)
    {
        var total = 0.0;
        for (var i = 0; i < p.Count; i++) total += Math.Sqrt(Pt.Dist2(p[i], p[(i + 1) % p.Count]));
        return total;
    }

    private static (int A, int B, double Distance) Closest(List<Pt> a, List<Pt> b)
    {
        var best = (A: 0, B: 0, D2: double.MaxValue);
        for (var i = 0; i < a.Count; i++)
        for (var j = 0; j < b.Count; j++)
        {
            var d2 = Pt.Dist2(a[i], b[j]);
            if (d2 < best.D2) best = (i, j, d2);
        }
        return (best.A, best.B, Math.Sqrt(best.D2));
    }

    /// <summary>Runs round <paramref name="a"/> from the touching point, then round <paramref name="b"/>,
    /// with <paramref name="b"/> turned whichever way lets the car drive straight on through the crossover.</summary>
    private static List<Pt> Splice(List<Pt> a, int ia, List<Pt> b, int ib)
    {
        var ra = Rotate(a, ia);
        var forward = Rotate(b, ib);
        var backward = forward.Take(1).Concat(forward.Skip(1).Reverse()).ToList();
        var b2 = Straightness(ra, forward) >= Straightness(ra, backward) ? forward : backward;
        return [.. ra, .. b2];
    }

    private static List<Pt> Rotate(List<Pt> p, int start) => [.. p.Skip(start), .. p.Take(start)];

    private static double Straightness(List<Pt> a, List<Pt> b)
    {
        const int k = 6;
        static (double X, double Y) Dir(Pt from, Pt to)
        {
            double dx = to.X - from.X, dy = to.Y - from.Y, len = Math.Max(1e-9, Math.Sqrt(dx * dx + dy * dy));
            return (dx / len, dy / len);
        }
        var aIn = Dir(a[^k], a[0]);
        var aOut = Dir(a[0], a[k]);
        var bIn = Dir(b[^k], b[0]);
        var bOut = Dir(b[0], b[k]);
        return aIn.X * bOut.X + aIn.Y * bOut.Y + bIn.X * aOut.X + bIn.Y * aOut.Y;
    }
}
