using System.Globalization;
using System.Text.RegularExpressions;

namespace F1Compare.Core;

public readonly record struct Pt(double X, double Y)
{
    public static double Dist2(Pt a, Pt b) => (a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y);
}

/// <summary>Scale + rotation + translation: x' = Ax - By + Tx, y' = Bx + Ay + Ty.</summary>
public readonly record struct Similarity(double A, double B, double Tx, double Ty)
{
    public static readonly Similarity Identity = new(1, 0, 0, 0);
    public double Scale => Math.Sqrt(A * A + B * B);
    public double Degrees => Math.Atan2(B, A) * 180 / Math.PI;
    public Pt Apply(Pt p) => new(A * p.X - B * p.Y + Tx, B * p.X + A * p.Y + Ty);
    public string ToSvg() => string.Create(CultureInfo.InvariantCulture, $"matrix({A:0.####} {B:0.####} {-B:0.####} {A:0.####} {Tx:0.##} {Ty:0.##})");
}

/// <summary>
/// The bundled drawings scale every layout to fill its own box, so two eras of one circuit do not
/// line up. This finds the transform that puts their shared tarmac on top of each other.
/// </summary>
public static partial class LayoutGeometry
{
    private const int Samples = 140;

    /// <summary>Share of the best-matching points used for fitting; the rest is assumed to be rebuilt track.</summary>
    private const double Kept = 0.5;

    [GeneratedRegex(@"[MLCZ]|-?\d*\.?\d+(?:e-?\d+)?", RegexOptions.IgnoreCase)]
    private static partial Regex PathTokens();

    /// <summary>Flattens absolute M/L/C/Z path data (all the assets use) to evenly spaced points.</summary>
    public static IReadOnlyList<Pt> Sample(string path, int count = Samples)
    {
        var points = new List<Pt>();
        var tokens = PathTokens().Matches(path).Select(m => m.Value).ToList();
        var i = 0;
        var command = 'M';
        Pt start = default, current = default;
        double Num() => double.Parse(tokens[i++], CultureInfo.InvariantCulture);
        while (i < tokens.Count)
        {
            if (tokens[i].Length == 1 && char.IsLetter(tokens[i][0])) command = tokens[i++][0];
            switch (command)
            {
                case 'M':
                    start = current = new(Num(), Num());
                    points.Add(current);
                    command = 'L';
                    break;
                case 'L':
                    current = new(Num(), Num());
                    points.Add(current);
                    break;
                case 'C':
                    Pt c1 = new(Num(), Num()), c2 = new(Num(), Num()), end = new(Num(), Num());
                    for (var k = 1; k <= 12; k++) points.Add(Bezier(current, c1, c2, end, k / 12.0));
                    current = end;
                    break;
                case 'Z':
                    points.Add(start);
                    current = start;
                    break;
                default:
                    throw new FormatException($"Unsupported path command '{command}'.");
            }
        }
        return Resample(points, count);
    }

    private static Pt Bezier(Pt a, Pt b, Pt c, Pt d, double t)
    {
        var u = 1 - t;
        double w0 = u * u * u, w1 = 3 * u * u * t, w2 = 3 * u * t * t, w3 = t * t * t;
        return new(w0 * a.X + w1 * b.X + w2 * c.X + w3 * d.X, w0 * a.Y + w1 * b.Y + w2 * c.Y + w3 * d.Y);
    }

    private static List<Pt> Resample(List<Pt> points, int count)
    {
        var total = 0.0;
        for (var i = 1; i < points.Count; i++) total += Math.Sqrt(Pt.Dist2(points[i - 1], points[i]));
        var step = total / count;
        var result = new List<Pt>(count) { points[0] };
        double walked = 0, next = step;
        for (var i = 1; i < points.Count && result.Count < count; i++)
        {
            var length = Math.Sqrt(Pt.Dist2(points[i - 1], points[i]));
            while (length > 0 && walked + length >= next && result.Count < count)
            {
                var t = (next - walked) / length;
                result.Add(new(points[i - 1].X + t * (points[i].X - points[i - 1].X), points[i - 1].Y + t * (points[i].Y - points[i - 1].Y)));
                next += step;
            }
            walked += length;
        }
        return result;
    }

    /// <summary>Transform that maps <paramref name="moving"/> onto <paramref name="target"/>.</summary>
    public static Similarity Align(IReadOnlyList<Pt> moving, IReadOnlyList<Pt> target)
    {
        // Try many rough starts on a thinned-out outline, then polish the best one on the full outline.
        Pt[] roughMoving = Thin(moving), roughTarget = Thin(target);
        var (mMin, mMax) = Bounds(moving);
        var (tMin, tMax) = Bounds(target);
        var starts = new List<(Similarity Fit, double Score)>();

        foreach (var scale in (double[])[0.55, 0.7, 0.8, 0.9, 1, 1.1, 1.25, 1.45])
        foreach (var fx in (double[])[0, 0.5, 1])
        foreach (var fy in (double[])[0, 0.5, 1])
        {
            // Start with one corner, edge or centre of the two bounding boxes matched up.
            var start = new Similarity(scale, 0,
                Lerp(tMin.X, tMax.X, fx) - scale * Lerp(mMin.X, mMax.X, fx),
                Lerp(tMin.Y, tMax.Y, fy) - scale * Lerp(mMin.Y, mMax.Y, fy));
            var fitted = Iterate(roughMoving, roughTarget, start, 3);
            starts.Add((fitted, Score(roughMoving, roughTarget, fitted)));
        }
        var best = starts.OrderBy(s => s.Score).Take(10)
            .Select(s => Iterate(roughMoving, roughTarget, s.Fit, 12))
            .MinBy(t => Score(roughMoving, roughTarget, t));
        return Iterate([.. moving], [.. target], best, 25);
    }

    private static Pt[] Thin(IReadOnlyList<Pt> points)
    {
        var every = Math.Max(1, points.Count / 60);
        return points.Where((_, i) => i % every == 0).ToArray();
    }

    private static Similarity Iterate(Pt[] moving, Pt[] target, Similarity t, int rounds)
    {
        for (var i = 0; i < rounds; i++)
        {
            var next = Fit(Pairs(moving, target, t));
            if (next.Scale is < 0.4 or > 2 || Math.Abs(next.Degrees) > 20) break;
            t = next;
        }
        return t;
    }

    private static double Lerp(double a, double b, double f) => a + (b - a) * f;

    private static List<(Pt From, Pt To)> Pairs(Pt[] moving, Pt[] target, Similarity t)
    {
        var pairs = new List<(Pt From, Pt To, double D)>(moving.Length + target.Length);
        var moved = moving.Select(t.Apply).ToArray();
        for (var i = 0; i < moved.Length; i++)
        {
            var (j, d) = Nearest(moved[i], target);
            pairs.Add((moving[i], target[j], d));
        }
        foreach (var p in target)
        {
            var (j, d) = Nearest(p, moved);
            pairs.Add((moving[j], p, d));
        }
        return pairs.OrderBy(p => p.D).Take((int)(pairs.Count * Kept)).Select(p => (p.From, p.To)).ToList();
    }

    private static double Score(Pt[] moving, Pt[] target, Similarity t)
    {
        var moved = moving.Select(t.Apply).ToArray();
        // Both directions count, otherwise shrinking one layout onto a corner of the other would win.
        return Half(moved, target) + Half(target, moved);

        static double Half(Pt[] a, Pt[] b) =>
            a.Select(p => Math.Min(Math.Sqrt(Nearest(p, b).D), 30)).Average();
    }

    private static (int Index, double D) Nearest(Pt p, Pt[] points)
    {
        var index = 0;
        var best = double.MaxValue;
        for (var i = 0; i < points.Length; i++)
        {
            var d = Pt.Dist2(p, points[i]);
            if (d < best) (best, index) = (d, i);
        }
        return (index, best);
    }

    /// <summary>Least-squares similarity for matched points.</summary>
    private static Similarity Fit(List<(Pt From, Pt To)> pairs)
    {
        double fx = pairs.Average(p => p.From.X), fy = pairs.Average(p => p.From.Y);
        double tx = pairs.Average(p => p.To.X), ty = pairs.Average(p => p.To.Y);
        double dot = 0, cross = 0, norm = 0;
        foreach (var (from, to) in pairs)
        {
            double x = from.X - fx, y = from.Y - fy, u = to.X - tx, v = to.Y - ty;
            dot += x * u + y * v;
            cross += x * v - y * u;
            norm += x * x + y * y;
        }
        if (norm == 0) return Similarity.Identity;
        double a = dot / norm, b = cross / norm;
        return new(a, b, tx - (a * fx - b * fy), ty - (b * fx + a * fy));
    }

    public static (Pt Min, Pt Max) Bounds(IEnumerable<Pt> points)
    {
        double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue;
        foreach (var p in points)
        {
            x0 = Math.Min(x0, p.X); y0 = Math.Min(y0, p.Y);
            x1 = Math.Max(x1, p.X); y1 = Math.Max(y1, p.Y);
        }
        return (new(x0, y0), new(x1, y1));
    }

    /// <summary>Runs of <paramref name="track"/> that lie away from <paramref name="other"/>: the tarmac that changed.</summary>
    public static IReadOnlyList<IReadOnlyList<Pt>> ChangedRuns(IReadOnlyList<Pt> track, IReadOnlyList<Pt> other, double tolerance)
    {
        var limit = tolerance * tolerance;
        var others = other.ToArray();
        var changed = track.Select(p => Nearest(p, others).D > limit).ToArray();
        var runs = new List<IReadOnlyList<Pt>>();
        if (changed.All(c => c)) return [[.. track, track[0]]];

        // Start on an unchanged point so a run crossing the start line stays in one piece.
        var offset = Array.IndexOf(changed, false);
        List<Pt>? run = null;
        for (var k = 1; k <= track.Count; k++)
        {
            var i = (offset + k) % track.Count;
            if (changed[i]) (run ??= [track[(i - 1 + track.Count) % track.Count]]).Add(track[i]);
            else if (run is not null)
            {
                run.Add(track[i]);
                if (run.Count > 3) runs.Add(run);
                run = null;
            }
        }
        return runs;
    }

    public static string ToPath(IEnumerable<Pt> points) =>
        "M" + string.Join("L", points.Select(p => string.Create(CultureInfo.InvariantCulture, $"{p.X:0.#} {p.Y:0.#}")));
}
