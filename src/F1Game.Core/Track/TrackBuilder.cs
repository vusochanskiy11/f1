using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using F1Compare.Core;

namespace F1Game.Core.Track;

/// <summary>Turns a layout drawing into a drivable, evenly spaced, closed track with barriers and scenery.</summary>
public static class TrackBuilder
{
    public const int Version = 2;
    public const double BridgeHeight = 8;
    public const double RampLength = 170;
    public const double HalfWidth = 6;
    public const double Spacing = 4;
    public const double MaxRunoff = 9;
    public const int GridSlots = 20;

    /// <param name="outline">The layout drawing, sampled, in drawing units.</param>
    /// <param name="metresPerUnit">Scale that gives the real lap length.</param>
    public static TrackMeshSpec Build(string slug, string layoutId, string name, string seasons,
        IReadOnlyList<Pt> outline, double metresPerUnit, int? altitude, IReadOnlyList<TerrainPoint>? terrain = null)
    {
        var points = outline.Select(p => new Pt(p.X * metresPerUnit, p.Y * metresPerUnit)).ToList();
        if (points.Count > 2 && Math.Sqrt(Pt.Dist2(points[0], points[^1])) < 1) points.RemoveAt(points.Count - 1);

        // Coarse even spacing, a light smoothing pass, then a Catmull-Rom spline at fine even spacing.
        // Some drawings double back on themselves at hairpins; smoothing turns that into a tiny loop, which is cut out.
        var coarse = RemoveLoops(Resample(points, 12), 30);
        for (var pass = 0; pass < 2; pass++) coarse = RemoveLoops(Smooth(coarse), 30);
        var centre = RemoveLoops(Resample(RemoveLoops(Resample(CatmullRom(coarse, 8), Spacing), 100), Spacing), 100);

        var (min, max) = LayoutGeometry.Bounds(centre);
        double cx = (min.X + max.X) / 2, cz = (min.Y + max.Y) / 2;
        centre = centre.Select(p => new Pt(Math.Round(p.X - cx, 2), Math.Round(p.Y - cz, 2))).ToList();

        var flat = centre.SelectMany(p => new[] { p.X, p.Y }).ToArray();
        var n = centre.Count;
        // Build a provisional model for tangents, distances and curvature.
        var probe = new TrackModel(Draft(slug, layoutId, name, seasons, flat, new double[n], new double[n], [], [1, 2], [], [], [], altitude));

        var ground = terrain is null ? null : Ground(probe, terrain);
        var (bridge, crossings) = Bridges(probe, ground);
        var (left, right) = Runoff(probe, bridge, crossings);
        double[]? elevation = null;
        if (ground is not null || bridge is not null)
            elevation = Enumerable.Range(0, n).Select(i => Math.Round((ground?[i] ?? 0) + (bridge?[i] ?? 0), 2)).ToArray();
        var kerbs = Kerbs(probe);
        int[] sectors = [probe.IndexAt(probe.Length / 3), probe.IndexAt(probe.Length * 2 / 3)];
        var grid = Enumerable.Range(0, GridSlots).Select(i =>
        {
            var (x, z, h) = probe.PointAt(-(8 + i * 8.0), i % 2 == 0 ? -2.6 : 2.6);
            return new GridSlotSpec(Math.Round(x, 2), Math.Round(z, 2), Math.Round(h, 4));
        }).ToArray();

        var withRunoff = new TrackModel(Draft(slug, layoutId, name, seasons, flat, left, right, kerbs, sectors, grid, [], [], altitude, elevation));
        var decor = Decor(withRunoff, slug);
        var (bMin, bMax) = LayoutGeometry.Bounds(centre);
        double[] bounds = [bMin.X, bMin.Y, bMax.X, bMax.Y];

        var draft = Draft(slug, layoutId, name, seasons, flat, left, right, kerbs, sectors, grid, decor, bounds, altitude, elevation, ground);
        return draft with { LengthM = Math.Round(withRunoff.Length, 1), Hash = Hash(draft) };
    }

    private static TrackMeshSpec Draft(string slug, string layoutId, string name, string seasons, double[] centre,
        double[] left, double[] right, int[][] kerbs, int[] sectors, GridSlotSpec[] grid, DecorSpec[] decor, double[] bounds, int? altitude,
        double[]? elevation = null, double[]? ground = null) =>
        new(Version, "", slug, layoutId, name, seasons, 0, HalfWidth, centre, left, right, kerbs, sectors, grid, decor, bounds, altitude, elevation, ground);

    private static string Hash(TrackMeshSpec spec)
    {
        var text = new StringBuilder().Append(spec.Version).Append('|').Append(spec.Slug).Append('|').Append(spec.LayoutId);
        foreach (var v in spec.Center.Concat(spec.RunoffLeft).Concat(spec.RunoffRight).Concat(spec.Elevation ?? [])) text.Append(',').Append(v.ToString("R", CultureInfo.InvariantCulture));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())))[..12].ToLowerInvariant();
    }

    /// <summary>Points at an even <paramref name="spacing"/> around a closed outline.</summary>
    public static List<Pt> Resample(IReadOnlyList<Pt> closed, double spacing)
    {
        var total = 0.0;
        for (var i = 0; i < closed.Count; i++) total += Math.Sqrt(Pt.Dist2(closed[i], closed[(i + 1) % closed.Count]));
        var count = Math.Max(8, (int)Math.Round(total / spacing));
        var step = total / count;
        var result = new List<Pt>(count);
        double walked = 0, next = 0;
        for (var i = 0; i < closed.Count && result.Count < count; i++)
        {
            Pt a = closed[i], b = closed[(i + 1) % closed.Count];
            var len = Math.Sqrt(Pt.Dist2(a, b));
            while (len > 0 && walked + len > next && result.Count < count)
            {
                var t = (next - walked) / len;
                result.Add(new(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t));
                next += step;
            }
            walked += len;
        }
        return result;
    }

    private static List<Pt> Smooth(List<Pt> p)
    {
        var n = p.Count;
        return Enumerable.Range(0, n).Select(i =>
        {
            Pt a = p[(i - 1 + n) % n], b = p[i], c = p[(i + 1) % n];
            return new Pt(0.25 * a.X + 0.5 * b.X + 0.25 * c.X, 0.25 * a.Y + 0.5 * b.Y + 0.25 * c.Y);
        }).ToList();
    }

    /// <summary>Closed centripetal Catmull-Rom spline through the points.</summary>
    private static List<Pt> CatmullRom(List<Pt> p, int perSegment)
    {
        var n = p.Count;
        var result = new List<Pt>(n * perSegment);
        for (var i = 0; i < n; i++)
        {
            Pt p0 = p[(i - 1 + n) % n], p1 = p[i], p2 = p[(i + 1) % n], p3 = p[(i + 2) % n];
            double t0 = 0, t1 = Knot(t0, p0, p1), t2 = Knot(t1, p1, p2), t3 = Knot(t2, p2, p3);
            for (var k = 0; k < perSegment; k++)
            {
                var t = t1 + (t2 - t1) * k / perSegment;
                var a1 = Mix(p0, p1, t0, t1, t);
                var a2 = Mix(p1, p2, t1, t2, t);
                var a3 = Mix(p2, p3, t2, t3, t);
                var b1 = Mix(a1, a2, t0, t2, t);
                var b2 = Mix(a2, a3, t1, t3, t);
                result.Add(Mix(b1, b2, t1, t2, t));
            }
        }
        return result;

        static double Knot(double t, Pt a, Pt b) => t + Math.Max(1e-3, Math.Pow(Pt.Dist2(a, b), 0.25));
        static Pt Mix(Pt a, Pt b, double ta, double tb, double t)
        {
            var w = (t - ta) / (tb - ta);
            return new(a.X + (b.X - a.X) * w, a.Y + (b.Y - a.Y) * w);
        }
    }

    /// <summary>Where the track crosses itself: the road on the bridge, the one underneath, and how far each is covered.</summary>
    private sealed record Crossing(int Up, int Down, double Flat, double Cover);

    /// <summary>
    /// Land height at each centreline point: the real terrain line is fitted onto the drawing, then each
    /// point takes the height of the terrain points around it, smoothed so the road has no steps.
    /// Null when the terrain does not fit the drawing (a layout the GeoJSON does not cover).
    /// </summary>
    private static double[]? Ground(TrackModel t, IReadOnlyList<TerrainPoint> terrain)
    {
        var n = t.N;
        var geo = ResampleTerrain(terrain, 400);
        var centre = Enumerable.Range(0, 400).Select(k => { var (x, z, _) = t.PointAt(t.Length * k / 400, 0); return new Pt(x, z); }).ToList();
        var fit = LayoutGeometry.Align(geo.Select(g => new Pt(g.X, g.Y)).ToList(), centre);
        var placed = geo.Select(g => (P: fit.Apply(new Pt(g.X, g.Y)), g.H)).ToList();

        // Reject a poor fit: the terrain line must lie along the track.
        var miss = placed.Average(g => Math.Sqrt(centre.Min(c => Pt.Dist2(c, g.P))));
        if (miss > Math.Max(40, t.Length * 0.012)) return null;

        var h = new double[n];
        for (var i = 0; i < n; i++)
        {
            double sum = 0, weight = 0;
            foreach (var (p, height) in placed.Select(g => (g.P, g.H)).OrderBy(g => Pt.Dist2(g.P, new Pt(t.X[i], t.Z[i]))).Take(4))
            {
                var w = 1 / (Math.Sqrt(Pt.Dist2(p, new Pt(t.X[i], t.Z[i]))) + 5);
                sum += height * w;
                weight += w;
            }
            h[i] = sum / weight;
        }
        for (var pass = 0; pass < 3; pass++)
        {
            var copy = (double[])h.Clone();
            for (var i = 0; i < n; i++)
            {
                var s = 0.0;
                for (var k = -10; k <= 10; k++) s += copy[(i + k + n) % n];
                h[i] = s / 21;
            }
        }
        var low = h.Min();
        return h.Select(v => Math.Round(v - low, 2)).ToArray();
    }

    private static List<TerrainPoint> ResampleTerrain(IReadOnlyList<TerrainPoint> p, int count)
    {
        var total = 0.0;
        var n = p.Count;
        for (var i = 0; i < n; i++) total += Dist(p[i], p[(i + 1) % n]);
        var result = new List<TerrainPoint>(count);
        double walked = 0, next = 0, step = total / count;
        for (var i = 0; i < n && result.Count < count; i++)
        {
            TerrainPoint a = p[i], b = p[(i + 1) % n];
            var len = Dist(a, b);
            while (len > 0 && walked + len > next && result.Count < count)
            {
                var u = (next - walked) / len;
                result.Add(new(a.X + (b.X - a.X) * u, a.Y + (b.Y - a.Y) * u, a.H + (b.H - a.H) * u));
                next += step;
            }
            walked += len;
        }
        return result;

        static double Dist(TerrainPoint a, TerrainPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
    }

    /// <summary>
    /// Finds where the track crosses itself and lifts one road onto a bridge with ramps either side,
    /// enough to clear the other road by <see cref="BridgeHeight"/>; the other road passes underneath.
    /// Returns the extra height of the bridge and ramps, over the ground.
    /// </summary>
    private static (double[]? Bridge, List<Crossing> Crossings) Bridges(TrackModel t, double[]? ground)
    {
        var n = t.N;
        var exclude = 3 * (HalfWidth + MaxRunoff);
        var cells = new SpatialGrid(t, 30);
        var close = new List<(int I, int J, double D)>();
        for (var i = 0; i < n; i++)
            foreach (var j in cells.Near(t.X[i], t.Z[i], HalfWidth))
            {
                if (j <= i || Math.Abs(t.Ahead(t.S[i], t.S[j])) < exclude) continue;
                var d = Math.Sqrt((t.X[j] - t.X[i]) * (t.X[j] - t.X[i]) + (t.Z[j] - t.Z[i]) * (t.Z[j] - t.Z[i]));
                // Roads that overlap at an angle cross; overlapping side by side is a shared stretch, not a bridge.
                var angle = Math.Abs(t.Tx[i] * t.Tz[j] - t.Tz[i] * t.Tx[j]);
                if (d < HalfWidth * 0.8 && angle > 0.3) close.Add((i, j, d));
            }

        // Each group of overlapping points is one crossing; its closest pair marks the middle.
        var crossings = new List<Crossing>();
        var elevation = new double[n];
        var used = new bool[close.Count];
        for (var a = 0; a < close.Count; a++)
        {
            if (used[a]) continue;
            var best = close[a];
            for (var b = a; b < close.Count; b++)
            {
                if (used[b] || Math.Abs(t.Ahead(t.S[close[b].I], t.S[best.I])) > 80 || Math.Abs(t.Ahead(t.S[close[b].J], t.S[best.J])) > 80) continue;
                used[b] = true;
                if (close[b].D < best.D) best = close[b];
            }
            var sin = Math.Max(0.3, Math.Abs(t.Tx[best.I] * t.Tz[best.J] - t.Tz[best.I] * t.Tx[best.J]));
            double G(int i) => ground?[i] ?? 0;
            // The road that is already higher goes over; on level ground, the straighter one.
            var higher = Math.Abs(G(best.I) - G(best.J)) > 3;
            var (up, down) = higher ? (G(best.I) > G(best.J) ? (best.I, best.J) : (best.J, best.I))
                : Bendiness(t, best.I) <= Bendiness(t, best.J) ? (best.I, best.J) : (best.J, best.I);
            var lift = Math.Max(0, G(down) + BridgeHeight - G(up));
            var flat = (HalfWidth + 2.5 + 3) / sin + 4;
            crossings.Add(new(up, down, flat, (HalfWidth + 1.5 + 1) / sin + 6));
            for (var k = 0; k < n; k++)
            {
                var d = Math.Abs(t.Ahead(t.S[up], t.S[k]));
                var x = d <= flat ? 1 : 1 - (d - flat) / RampLength;
                if (x <= 0) continue;
                elevation[k] = Math.Max(elevation[k], lift * x * x * (3 - 2 * x));
            }
        }
        return crossings.Count == 0 ? (null, crossings) : (elevation.Select(e => Math.Round(e, 2)).ToArray(), crossings);
    }

    private static double Bendiness(TrackModel t, int i)
    {
        var sum = 0.0;
        for (var k = -30; k <= 30; k++) sum += Math.Abs(t.Curvature[(i + k + t.N) % t.N]);
        return sum;
    }

    /// <summary>
    /// Barrier distance per side: full run-off in open country, shared between two stretches of
    /// track that run close together, close walls on a bridge and in the passage under it.
    /// </summary>
    private static (double[] Left, double[] Right) Runoff(TrackModel t, double[]? elevation, List<Crossing> crossings)
    {
        var elev = elevation ?? new double[t.N];
        var n = t.N;
        double[] left = new double[n], right = new double[n];
        Array.Fill(left, MaxRunoff);
        Array.Fill(right, MaxRunoff);
        var crossing = new bool[n];
        var exclude = 3 * (HalfWidth + MaxRunoff);
        var cells = new SpatialGrid(t, 30);
        for (var i = 0; i < n; i++)
        {
            foreach (var j in cells.Near(t.X[i], t.Z[i], 2 * (HalfWidth + MaxRunoff) + 2))
            {
                if (Math.Abs(t.Ahead(t.S[i], t.S[j])) < exclude || Math.Abs(elev[i] - elev[j]) > 3) continue;
                double dx = t.X[j] - t.X[i], dz = t.Z[j] - t.Z[i];
                var d = Math.Sqrt(dx * dx + dz * dz);
                if (Crosses(t, i, j)) { crossing[i] = true; continue; }
                var room = Math.Max(1, (d - 2 * HalfWidth) / 2 - 0.4);
                var side = -dx * t.Tz[i] + dz * t.Tx[i] >= 0 ? right : left;
                side[i] = Math.Min(side[i], room);
            }
            // Inside a tight corner the barrier must stay outside the inner kerb's circle.
            var k = t.Curvature[i];
            if (Math.Abs(k) > 1e-4)
            {
                var inner = Math.Max(0.8, 1 / Math.Abs(k) - HalfWidth - 1.5);
                var side = k > 0 ? right : left;
                side[i] = Math.Min(side[i], inner);
            }
        }
        left = Soften(left);
        right = Soften(right);
        // Widen crossings a little so no wall stands across the other road.
        for (var i = 0; i < n; i++)
        {
            if (!crossing[i]) continue;
            for (var k = -6; k <= 6; k++) left[(i + k + n) % n] = right[(i + k + n) % n] = -1;
        }
        // Parapets along a raised road, and walls either side of the passage under a bridge.
        for (var i = 0; i < n; i++)
        {
            var wall = elev[i] > 0.5 ? 1.5 : double.MaxValue;
            foreach (var c in crossings)
                if (Math.Abs(t.Ahead(t.S[c.Down], t.S[i])) <= c.Cover) wall = Math.Min(wall, 2);
            if (wall == double.MaxValue) continue;
            left[i] = left[i] < 0 ? wall : Math.Min(left[i], wall);
            right[i] = right[i] < 0 ? wall : Math.Min(right[i], wall);
        }
        return (left.Select(v => v < 0 ? -1 : Math.Round(v, 1)).ToArray(), right.Select(v => v < 0 ? -1 : Math.Round(v, 1)).ToArray());
    }

    /// <summary>Cuts out loops where the outline crosses itself within <paramref name="span"/> points.</summary>
    private static List<Pt> RemoveLoops(List<Pt> p, int span)
    {
        for (var guard = 0; guard < 50; guard++)
        {
            var n = p.Count;
            var cut = false;
            for (var i = 0; i < n && !cut; i++)
            for (var k = 2; k <= span && k < n - 1 && !cut; k++)
            {
                var j = (i + k) % n;
                if (Intersection(p[i], p[(i + 1) % n], p[j], p[(j + 1) % n]) is not { } x) continue;
                // Keep the long way round: drop the points inside the loop.
                var keep = new List<Pt>(n) { x };
                for (var m = (j + 1) % n; m != (i + 1) % n; m = (m + 1) % n) keep.Add(p[m]);
                p = keep;
                cut = true;
            }
            if (!cut) return p;
        }
        return p;
    }

    private static Pt? Intersection(Pt a, Pt b, Pt c, Pt d)
    {
        double rX = b.X - a.X, rY = b.Y - a.Y, sX = d.X - c.X, sY = d.Y - c.Y;
        var den = rX * sY - rY * sX;
        if (Math.Abs(den) < 1e-12) return null;
        double t = ((c.X - a.X) * sY - (c.Y - a.Y) * sX) / den, u = ((c.X - a.X) * rY - (c.Y - a.Y) * rX) / den;
        return t is > 0 and < 1 && u is > 0 and < 1 ? new Pt(a.X + t * rX, a.Y + t * rY) : null;
    }

    private static bool Crosses(TrackModel t, int i, int j)
    {
        int i2 = (i + 1) % t.N, j2 = (j + 1) % t.N;
        double Side(int a, int b, int c) => (t.X[b] - t.X[a]) * (t.Z[c] - t.Z[a]) - (t.Z[b] - t.Z[a]) * (t.X[c] - t.X[a]);
        return Side(i, i2, j) * Side(i, i2, j2) < 0 && Side(j, j2, i) * Side(j, j2, i2) < 0;
    }

    /// <summary>Lower neighbours pull a point down, then a moving average evens out the steps.</summary>
    private static double[] Soften(double[] v)
    {
        var n = v.Length;
        var low = new double[n];
        for (var i = 0; i < n; i++)
        {
            var m = double.MaxValue;
            for (var k = -5; k <= 5; k++) m = Math.Min(m, v[(i + k + n) % n]);
            low[i] = m;
        }
        var avg = new double[n];
        for (var i = 0; i < n; i++)
        {
            var s = 0.0;
            for (var k = -5; k <= 5; k++) s += low[(i + k + n) % n];
            avg[i] = Math.Min(v[i], s / 11);
        }
        return avg;
    }

    private static int[][] Kerbs(TrackModel t)
    {
        var runs = new List<int[]>();
        var n = t.N;
        var corner = t.Curvature.Select(k => Math.Abs(k) > 1 / 220.0).ToArray();
        if (corner.All(c => c)) return [[0, n - 1]];
        var start = Array.IndexOf(corner, false);
        int? from = null;
        for (var k = 1; k <= n; k++)
        {
            var i = (start + k) % n;
            if (corner[i]) from ??= i;
            else if (from is { } f)
            {
                var length = (i - f + n) % n;
                if (length >= 3) runs.Add([(f - 2 + n) % n, (i + 1) % n]);
                from = null;
            }
        }
        return [.. runs];
    }

    private static DecorSpec[] Decor(TrackModel t, string slug)
    {
        var decor = new List<DecorSpec> { new("gantry", t.X[0], t.Z[0], Math.Atan2(t.Tz[0], t.Tx[0]), 2 * (HalfWidth + 2)) };
        var cells = new SpatialGrid(t, 30);
        bool Clear(double x, double z, double room) => cells.Nearest(x, z, room + 1) > room;

        void Stand(double s, int side, double length)
        {
            var i = t.IndexAt(s);
            var run = (side > 0 ? t.RunoffRight : t.RunoffLeft)[i];
            if (run < 0 || t.Elevation[i] - t.Ground[i] > 0.5) return;
            var (x, z, h) = t.PointAt(s, side * (HalfWidth + run + 9));
            // A stand's rows rise to its left, so one on the right of the track is turned round to face it.
            var yaw = side > 0 ? h + Math.PI : h;
            if (Clear(x, z, HalfWidth + 10)) decor.Add(new("stand", Math.Round(x, 1), Math.Round(z, 1), Math.Round(yaw, 3), length));
        }

        // Grandstands along the start straight, and outside the three tightest corners.
        for (var s = -160.0; s <= 160; s += 55) Stand(s, -1, 45);
        var corners = Enumerable.Range(0, t.N).OrderByDescending(i => Math.Abs(t.Curvature[i])).ToList();
        var picked = new List<int>();
        foreach (var i in corners)
        {
            if (picked.Count == 3) break;
            if (picked.Any(p => Math.Abs(t.Ahead(t.S[p], t.S[i])) < 400)) continue;
            picked.Add(i);
            Stand(t.S[i], t.Curvature[i] > 0 ? -1 : 1, 50);
        }

        // Trees, placed the same way every time for a given circuit.
        var random = new Random(StableSeed(slug));
        double minX = t.X.Min() - 160, maxX = t.X.Max() + 160, minZ = t.Z.Min() - 160, maxZ = t.Z.Max() + 160;
        for (var attempt = 0; attempt < 3000 && decor.Count(d => d.Kind == "tree") < 260; attempt++)
        {
            double x = minX + random.NextDouble() * (maxX - minX), z = minZ + random.NextDouble() * (maxZ - minZ);
            var d = cells.Nearest(x, z, 200);
            if (d > HalfWidth + MaxRunoff + 14 && d < 200)
                decor.Add(new("tree", Math.Round(x, 1), Math.Round(z, 1), 0, Math.Round(5 + random.NextDouble() * 6, 1)));
        }
        return [.. decor];
    }

    private static int StableSeed(string text)
    {
        var hash = 17;
        foreach (var c in text) hash = unchecked(hash * 31 + c);
        return hash;
    }

    /// <summary>Buckets centreline points so nearby-point queries stay fast on long circuits.</summary>
    private sealed class SpatialGrid
    {
        private readonly TrackModel _t;
        private readonly double _cell;
        private readonly Dictionary<(int, int), List<int>> _cells = [];

        public SpatialGrid(TrackModel t, double cell)
        {
            _t = t;
            _cell = cell;
            for (var i = 0; i < t.N; i++)
            {
                var key = Key(t.X[i], t.Z[i]);
                if (!_cells.TryGetValue(key, out var list)) _cells[key] = list = [];
                list.Add(i);
            }
        }

        private (int, int) Key(double x, double z) => ((int)Math.Floor(x / _cell), (int)Math.Floor(z / _cell));

        public IEnumerable<int> Near(double x, double z, double radius)
        {
            var (cx, cz) = Key(x, z);
            var r = (int)Math.Ceiling(radius / _cell);
            for (var i = cx - r; i <= cx + r; i++)
            for (var j = cz - r; j <= cz + r; j++)
            {
                if (!_cells.TryGetValue((i, j), out var list)) continue;
                foreach (var k in list) yield return k;
            }
        }

        /// <summary>Distance to the nearest centreline point, capped at <paramref name="limit"/>.</summary>
        public double Nearest(double x, double z, double limit)
        {
            var best = limit * limit;
            foreach (var i in Near(x, z, limit))
            {
                double dx = _t.X[i] - x, dz = _t.Z[i] - z;
                best = Math.Min(best, dx * dx + dz * dz);
            }
            return Math.Sqrt(best);
        }
    }
}
