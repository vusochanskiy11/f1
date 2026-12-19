namespace F1Game.Core.Track;

/// <summary>Where a car is relative to the centreline.</summary>
/// <param name="Seg">Segment from point Seg to Seg + 1.</param>
/// <param name="S">Distance from the start line, 0..Length.</param>
/// <param name="Offset">Metres to the right of the centreline (negative is left).</param>
/// <param name="T">Position along the segment, 0..1.</param>
public readonly record struct TrackPos(int Seg, double S, double Offset, double T);

/// <summary>
/// The physics view of a track. Mirrored line for line by wwwroot/game/track.js, so the
/// client predicts its car on the same geometry the server uses.
/// </summary>
public sealed class TrackModel
{
    private const int Window = 25;
    private const double LostDistance = 60;

    public int N { get; }
    public double[] X { get; }
    public double[] Z { get; }
    /// <summary>Distance from the start line to point i.</summary>
    public double[] S { get; }
    public double[] SegLen { get; }
    public double[] Tx { get; }
    public double[] Tz { get; }
    public double[] RunoffLeft { get; }
    public double[] RunoffRight { get; }
    /// <summary>Height of the road at each point, metres; zero except on bridges and their ramps.</summary>
    public double[] Elevation { get; }
    /// <summary>Height of the land at each point (below a bridge deck, the ground under it).</summary>
    public double[] Ground { get; }
    /// <summary>Signed curvature at each point, 1/m; positive turns right.</summary>
    public double[] Curvature { get; }
    public double Length { get; }
    public double HalfWidth { get; }
    public double Sector2S { get; }
    public double Sector3S { get; }
    public TrackMeshSpec Spec { get; }

    public TrackModel(TrackMeshSpec spec)
    {
        Spec = spec;
        N = spec.Center.Length / 2;
        X = new double[N];
        Z = new double[N];
        for (var i = 0; i < N; i++)
        {
            X[i] = spec.Center[2 * i];
            Z[i] = spec.Center[2 * i + 1];
        }
        S = new double[N];
        SegLen = new double[N];
        Tx = new double[N];
        Tz = new double[N];
        var total = 0.0;
        for (var i = 0; i < N; i++)
        {
            var j = (i + 1) % N;
            double dx = X[j] - X[i], dz = Z[j] - Z[i];
            var len = Math.Sqrt(dx * dx + dz * dz);
            S[i] = total;
            SegLen[i] = len;
            Tx[i] = len > 0 ? dx / len : 1;
            Tz[i] = len > 0 ? dz / len : 0;
            total += len;
        }
        Length = total;
        HalfWidth = spec.HalfWidthM;
        RunoffLeft = spec.RunoffLeft;
        RunoffRight = spec.RunoffRight;
        Elevation = spec.Elevation ?? new double[N];
        Ground = spec.Ground ?? new double[N];
        Sector2S = S[spec.Sectors[0]];
        Sector3S = S[spec.Sectors[1]];
        Curvature = ComputeCurvature();
    }

    private double[] ComputeCurvature()
    {
        var raw = new double[N];
        for (var i = 0; i < N; i++)
        {
            var p = (i - 1 + N) % N;
            var turn = Math.Atan2(Tx[p] * Tz[i] - Tz[p] * Tx[i], Tx[p] * Tx[i] + Tz[p] * Tz[i]);
            raw[i] = turn / Math.Max(0.5, (SegLen[p] + SegLen[i]) / 2);
        }
        var smooth = new double[N];
        for (var i = 0; i < N; i++)
        {
            var sum = 0.0;
            for (var k = -3; k <= 3; k++) sum += raw[(i + k + N) % N];
            smooth[i] = sum / 7;
        }
        return smooth;
    }

    public TrackPos Locate(double x, double z, int hint)
    {
        var best = Search(x, z, hint - Window, hint + Window);
        if (best.Dist2 > LostDistance * LostDistance) best = Search(x, z, 0, N - 1);
        return best.Pos;
    }

    private (TrackPos Pos, double Dist2) Search(double x, double z, int from, int to)
    {
        var bestD = double.MaxValue;
        var bestPos = default(TrackPos);
        for (var k = from; k <= to; k++)
        {
            var i = ((k % N) + N) % N;
            double rx = x - X[i], rz = z - Z[i];
            var t = SegLen[i] > 0 ? (rx * Tx[i] + rz * Tz[i]) / SegLen[i] : 0;
            if (t < 0) t = 0;
            else if (t > 1) t = 1;
            double px = X[i] + Tx[i] * SegLen[i] * t, pz = Z[i] + Tz[i] * SegLen[i] * t;
            double dx = x - px, dz = z - pz;
            var d2 = dx * dx + dz * dz;
            if (d2 < bestD)
            {
                bestD = d2;
                // Right-hand normal is (-Tz, Tx).
                bestPos = new(i, S[i] + SegLen[i] * t, -dx * Tz[i] + dz * Tx[i], t);
            }
        }
        return (bestPos, bestD);
    }

    /// <summary>Barrier distance from the track edge on the side of <paramref name="offset"/>; -1 for none.</summary>
    public double RunoffAt(in TrackPos pos)
    {
        var side = pos.Offset >= 0 ? RunoffRight : RunoffLeft;
        double a = side[pos.Seg], b = side[(pos.Seg + 1) % N];
        if (a < 0 || b < 0) return -1;
        return a + (b - a) * pos.T;
    }

    public int IndexAt(double s)
    {
        s = Wrap(s);
        int lo = 0, hi = N - 1;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) / 2;
            if (S[mid] <= s) lo = mid; else hi = mid - 1;
        }
        return lo;
    }

    public double Wrap(double s) => ((s % Length) + Length) % Length;

    /// <summary>World position and heading at a distance along the track and an offset from the centreline.</summary>
    public (double X, double Z, double Heading) PointAt(double s, double offset)
    {
        s = Wrap(s);
        var i = IndexAt(s);
        var t = SegLen[i] > 0 ? (s - S[i]) / SegLen[i] : 0;
        double x = X[i] + Tx[i] * SegLen[i] * t, z = Z[i] + Tz[i] * SegLen[i] * t;
        return (x - Tz[i] * offset, z + Tx[i] * offset, Math.Atan2(Tz[i], Tx[i]));
    }

    public double CurvatureAt(double s) => Curvature[IndexAt(s)];

    /// <summary>Rise per metre of segment <paramref name="seg"/>; positive is uphill.</summary>
    public double SlopeAt(int seg) => SegLen[seg] > 0 ? (Elevation[(seg + 1) % N] - Elevation[seg]) / SegLen[seg] : 0;

    /// <summary>Road height at a distance along the track.</summary>
    public double ElevationAt(double s)
    {
        s = Wrap(s);
        var i = IndexAt(s);
        var t = SegLen[i] > 0 ? (s - S[i]) / SegLen[i] : 0;
        return Elevation[i] + (Elevation[(i + 1) % N] - Elevation[i]) * t;
    }

    /// <summary>Signed distance from <paramref name="from"/> forward to <paramref name="to"/>, in -L/2..L/2.</summary>
    public double Ahead(double from, double to)
    {
        var d = Wrap(to - from);
        return d > Length / 2 ? d - Length : d;
    }
}
