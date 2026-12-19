using System.Runtime.CompilerServices;
using F1Game.Core.Physics;
using F1Game.Core.Track;

namespace F1Game.Core.Race;

/// <summary>Racing line and corner speeds for a track, shared by every bot on it.</summary>
public sealed class TrackAi
{
    private static readonly ConditionalWeakTable<TrackModel, TrackAi> Cache = [];
    private readonly Dictionary<(PhysicsPreset, int), double[]> _profiles = [];
    private readonly TrackModel _track;

    /// <summary>Lateral target per point: towards the inside at apexes, back out between corners.</summary>
    public double[] Line { get; }

    private TrackAi(TrackModel track)
    {
        _track = track;
        var n = track.N;
        Line = new double[n];
        var room = track.HalfWidth - 1.8;
        for (var i = 0; i < n; i++)
        {
            var sum = 0.0;
            for (var k = -12; k <= 12; k++) sum += track.Curvature[(i + k + n) % n];
            Line[i] = Math.Clamp(sum / 25 * 900, -1, 1) * room;
        }
    }

    public static TrackAi For(TrackModel track) => Cache.GetValue(track, t => new TrackAi(t));

    /// <summary>Highest safe speed at each point for a given grip factor, with braking zones worked back from corners.</summary>
    public double[] Profile(PhysicsParams p, PhysicsPreset preset, double grip)
    {
        var key = (preset, (int)Math.Round(grip * 1000));
        lock (_profiles)
        {
            if (_profiles.TryGetValue(key, out var cached)) return cached;
            var n = _track.N;
            var v = new double[n];
            for (var i = 0; i < n; i++)
            {
                var k = Math.Abs(_track.Curvature[i]);
                var a = grip * p.GripAero;
                v[i] = k > a + 1e-6 ? Math.Min(95, Math.Sqrt(grip * p.GripBase / (k - a))) : 95;
            }
            for (var lap = 0; lap < 2; lap++)
            for (var k = n - 1; k >= 0; k--)
            {
                var next = v[(k + 1) % n];
                var decel = 0.82 * (p.BrakeBase + p.BrakeAero * next * next) + p.DragK * next * next;
                v[k] = Math.Min(v[k], Math.Sqrt(next * next + 2 * decel * _track.SegLen[k]));
            }
            return _profiles[key] = v;
        }
    }
}

/// <summary>What a bot can see of another car.</summary>
public readonly record struct Neighbour(double S, double Offset, double Speed);

/// <summary>Drives one car: follows the racing line at the speed its pace allows, and goes round slower cars.</summary>
public sealed class BotDriver
{
    private readonly TrackModel _track;
    private readonly TrackAi _ai;
    private readonly PhysicsParams _p;
    private readonly double[] _profile;
    private readonly double _aggression;
    private readonly double _lane;
    private double _passShift;

    /// <summary>Grip factor this bot drives to; also passed to physics as its skill.</summary>
    public double Skill { get; }
    public int ReactionTicks { get; }

    public BotDriver(TrackModel track, PhysicsParams p, PhysicsPreset preset, double pace, double aggression, int seed)
    {
        _track = track;
        _ai = TrackAi.For(track);
        _p = p;
        Skill = 0.955 + 0.045 * pace;
        _profile = _ai.Profile(p, preset, Skill * 0.97);
        _aggression = aggression;
        var random = new Random(seed);
        _lane = (random.NextDouble() - 0.5) * 1.2;
        ReactionTicks = 10 + random.Next(20);
    }

    public CarInput Drive(in CarState c, IReadOnlyList<Neighbour> others)
    {
        var speed = Math.Abs(c.VLong);
        var room = _track.HalfWidth - 1.2;

        // Look for a slower car just ahead in our lane and pick a side to pass it.
        Neighbour? blocker = null;
        var gap = double.MaxValue;
        foreach (var o in others)
        {
            var ahead = _track.Ahead(c.S, o.S);
            if (ahead is <= 2 or > 40 || Math.Abs(o.Offset - (c.Offset)) > 2.6) continue;
            if (ahead < gap) { gap = ahead; blocker = o; }
        }
        var wantShift = 0.0;
        var cap = double.MaxValue;
        if (blocker is { } b && speed > b.Speed - 1)
        {
            var goLeft = b.Offset > 0 || (b.Offset > -room + 3 && _passShift < 0);
            wantShift = (goLeft ? b.Offset - 3.4 : b.Offset + 3.4) - _ai.Line[c.Seg];
            if (gap < 9 + 5 * (1 - _aggression)) cap = b.Speed - 0.5;
        }
        _passShift += Math.Clamp(wantShift - _passShift, -0.08, 0.08);

        var look = 6 + speed * 0.45;
        var target = c.S + look;
        var i = _track.IndexAt(target);
        var offset = Math.Clamp(_ai.Line[i] + _lane + _passShift, -room, room);
        var (px, pz, _) = _track.PointAt(target, offset);
        double fx = Math.Cos(c.Heading), fz = Math.Sin(c.Heading);
        double dx = px - c.X, dz = pz - c.Z;
        var alpha = Math.Atan2(-dx * fz + dz * fx, dx * fx + dz * fz);
        var delta = Math.Atan(2 * _p.Wheelbase * Math.Sin(alpha) / look);
        var steerMax = _p.SteerMax / (1 + speed / _p.SteerFalloff);
        var steer = Math.Clamp(delta / steerMax, -1, 1);

        var vt = Math.Min(cap, _profile[_track.IndexAt(c.S + speed * 0.2 + 2)]);
        if (c.OffTrack) vt = Math.Min(vt, 45);
        if (speed > vt + 0.5) return new(steer, 0, Math.Clamp((speed - vt) / 6, 0.2, 1));
        return new(steer, Math.Clamp((vt - speed) / 2 + 0.6, 0, 1), 0);
    }
}
