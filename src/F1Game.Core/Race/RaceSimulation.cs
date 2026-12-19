using System.Collections.Concurrent;
using F1Game.Core.Physics;
using F1Game.Core.Protocol;
using F1Game.Core.Track;

namespace F1Game.Core.Race;

public enum CarKind { Bot, Human }

/// <summary>One car in a race, driven by a person, a bot, or a bot standing in for a person.</summary>
public sealed class RaceCar
{
    internal RaceCar(int slot, GridDriver driver, BotDriver bot) { Slot = slot; Driver = driver; Bot = bot; }

    public int Slot { get; }
    public GridDriver Driver { get; }
    public BotDriver Bot { get; }
    public CarKind Kind { get; internal set; }
    public string? PlayerToken { get; internal set; }
    public string? Nickname { get; internal set; }

    /// <summary>A bot is driving this person's car: not connected, not loaded yet, or gone.</summary>
    public bool StandIn { get; set; }
    /// <summary>Set by the room for a player whose connection is too slow for fair contact.</summary>
    public bool LagGhost { get; set; }
    public uint? DisconnectedAtTick { get; set; }

    public ConcurrentQueue<ClientInputDto> Inputs { get; } = new();
    public CarState State;
    public uint AckSeq { get; private set; }
    internal ClientInputDto CurrentInput;

    public int LapsDone { get; private set; }
    internal bool CrossedStart;
    internal int Checkpoints;
    internal uint LapStartTick;
    public List<int> LapTimes { get; } = [];
    public int? BestLapMs => LapTimes.Count == 0 ? null : LapTimes.Min();
    public bool Finished { get; private set; }
    public uint FinishTick { get; private set; }
    public int FinishOrder { get; private set; }
    public bool Retired { get; private set; }
    public string? RetiredReason { get; private set; }
    public int Warnings { get; private set; }
    public int PenaltySeconds { get; private set; }
    public int Rank { get; internal set; }
    public bool Drs { get; private set; }
    internal bool WasOff;
    internal uint GhostUntil;
    internal int StuckTicks;

    internal void CompleteLap(int ms) { LapTimes.Add(ms); LapsDone++; }
    internal void Finish(uint tick, int order) { Finished = true; FinishTick = tick; FinishOrder = order; }
    internal void Retire(string reason) { Retired = true; RetiredReason = reason; }
    internal void Warn() { Warnings++; if (Warnings % 3 == 0) PenaltySeconds += 5; }
    internal void SetDrs(bool on) => Drs = on;
    internal void Ack(uint seq) => AckSeq = seq;

    public bool BotControlled => Kind == CarKind.Bot || StandIn || Finished;
}

public sealed record LapEvent(int Slot, int Lap, int LapMs, int GapToLeaderMs, bool IsPersonalBest, uint Tick);

/// <summary>
/// The authoritative race: a fixed 60 Hz step of every car, lap counting with checkpoints, track
/// limits, slipstream, DRS, contact, and the finish.
/// </summary>
public sealed class RaceSimulation
{
    public const int TicksPerSecond = 60;
    public const int Checkpoints = 12;
    private const int AllCheckpoints = (1 << Checkpoints) - 1;
    private const int StartGhostTicks = 3 * TicksPerSecond;
    private const int RunOutTicks = 60 * TicksPerSecond;
    public const int StandInLimitTicks = 60 * TicksPerSecond;

    private readonly List<uint> _leaderLapTicks = [];
    private readonly List<LapEvent> _pendingLaps = [];
    private readonly List<int[]> _keyframes = [];
    private readonly Neighbour[] _neighbours;
    private int _finishers;

    public TrackModel Track { get; }
    public PhysicsParams Params { get; }
    public PhysicsPreset Preset { get; }
    public int LapCount { get; }
    public IReadOnlyList<RaceCar> Cars { get; }
    public uint Tick { get; private set; }
    public uint GoTick { get; private set; }
    public RacePhase Phase { get; private set; } = RacePhase.Loading;
    public uint? LeaderFinishTick { get; private set; }
    public IReadOnlyList<int[]> Keyframes => _keyframes;

    /// <param name="slots">Grid slot index and the driver who starts there.</param>
    public RaceSimulation(TrackModel track, PhysicsPreset preset, int lapCount, IEnumerable<(int Slot, GridDriver Driver, string? PlayerToken, string? Nickname)> slots)
    {
        Track = track;
        Preset = preset;
        Params = PhysicsParams.For(preset);
        LapCount = lapCount;
        var cars = new List<RaceCar>();
        foreach (var (slot, driver, token, nickname) in slots)
        {
            var car = new RaceCar(slot, driver, new BotDriver(track, Params, preset, driver.Pace, driver.Aggression, slot * 7919 + 17))
            {
                Kind = token is null ? CarKind.Bot : CarKind.Human,
                PlayerToken = token,
                Nickname = nickname,
                StandIn = token is not null
            };
            var g = track.Spec.Grid[slot];
            car.State = new CarState { X = g.X, Z = g.Z, Heading = g.Yaw };
            var pos = track.Locate(g.X, g.Z, track.IndexAt(track.Length - 8 - slot * 8));
            car.State.Seg = pos.Seg;
            car.State.S = pos.S;
            car.State.Offset = pos.Offset;
            cars.Add(car);
        }
        Cars = cars;
        _neighbours = new Neighbour[cars.Count];
        UpdateRanks();
    }

    public void BeginCountdown(int ticks)
    {
        if (Phase != RacePhase.Loading) return;
        Phase = RacePhase.Countdown;
        GoTick = Tick + (uint)ticks;
    }

    public List<LapEvent> DrainLapEvents()
    {
        var list = new List<LapEvent>(_pendingLaps);
        _pendingLaps.Clear();
        return list;
    }

    /// <summary>Distance covered since the start, in metres; negative on the grid before the line.</summary>
    public double Distance(RaceCar car) => car.LapsDone * Track.Length + (car.CrossedStart ? car.State.S : car.State.S - Track.Length);

    public void Step()
    {
        var tick = Tick;
        var blockStart = tick % 2 == 0;
        foreach (var car in Cars)
        {
            if (car.Kind != CarKind.Human) continue;
            // Each input covers two ticks; a backlog is trimmed so a lagging client does not drive in the past.
            if (!blockStart) continue;
            while (car.Inputs.Count > 3 && car.Inputs.TryDequeue(out var old)) car.Ack(old.InputSeq);
            if (car.Inputs.TryDequeue(out var input))
            {
                car.CurrentInput = input;
                car.Ack(input.InputSeq);
            }
        }

        if (Phase == RacePhase.Countdown && tick >= GoTick)
        {
            Phase = RacePhase.Racing;
            foreach (var car in Cars) car.LapStartTick = GoTick;
        }
        if (Phase == RacePhase.Racing) Drive(tick);
        Tick++;
    }

    private void Drive(uint tick)
    {
        var sinceGo = tick - GoTick;
        for (var i = 0; i < Cars.Count; i++)
        {
            var o = Cars[i];
            _neighbours[i] = new(o.State.S, o.State.Offset, o.State.VLong);
        }

        foreach (var car in Cars)
        {
            if (car.Retired) continue;
            if (car.StandIn && car.DisconnectedAtTick is { } gone && (long)tick - gone > StandInLimitTicks)
            {
                car.Retire("Disconnected");
                car.State.VLong = car.State.VLat = 0;
                continue;
            }

            CarInput input;
            var flags = InputFlags.None;
            if (car.BotControlled)
            {
                if (car.Kind == CarKind.Bot && sinceGo < car.Bot.ReactionTicks) input = CarInput.None;
                else input = car.Bot.Drive(car.State, Others(car));
                if (car.Finished) input = input with { Throttle = Math.Min(input.Throttle, 0.45) };
            }
            else
            {
                var w = car.CurrentInput;
                input = new(Quantization.FromSteer(w.Steer), Quantization.FromUnitByte(w.Throttle), Quantization.FromUnitByte(w.Brake));
                flags = w.Flags;
            }

            if ((flags & InputFlags.ResetCar) != 0 && Math.Abs(car.State.VLong) < 30)
            {
                CarPhysics.Reset(ref car.State, Track);
                car.GhostUntil = tick + 3 * TicksPerSecond;
                car.CurrentInput = car.CurrentInput with { Flags = car.CurrentInput.Flags & ~InputFlags.ResetCar };
            }

            var dragMul = Slipstream(car);
            var wantsDrs = car.BotControlled ? !car.Finished && input.Brake == 0 : (flags & InputFlags.Drs) != 0;
            car.SetDrs(wantsDrs && input.Brake == 0 && DrsAllowed(car));
            if (car.Drs) dragMul *= 0.75;

            var before = car.State.S;
            var skill = car.BotControlled && car.Kind == CarKind.Bot ? car.Bot.Skill : car.StandIn ? 0.97 : 1;
            CarPhysics.Step(ref car.State, input, Track, Params, dragMul, skill);
            Laps(car, before, tick);
            TrackLimits(car);

            var stuck = Math.Abs(car.State.VLong) < 1.5 && !car.Finished;
            car.StuckTicks = stuck ? car.StuckTicks + 1 : 0;
            if (car.BotControlled && car.StuckTicks > 150)
            {
                CarPhysics.Reset(ref car.State, Track);
                car.GhostUntil = tick + 3 * TicksPerSecond;
                car.StuckTicks = 0;
            }
        }

        Contacts(tick);
        UpdateRanks();
        if (sinceGo % TicksPerSecond == 0) Keyframe(sinceGo);

        var done = Cars.All(c => c.Finished || c.Retired);
        if (done || (LeaderFinishTick is { } lf && (long)tick - lf > RunOutTicks)) Phase = RacePhase.Finished;
    }

    private IReadOnlyList<Neighbour> Others(RaceCar car)
    {
        var list = new List<Neighbour>(Cars.Count);
        for (var i = 0; i < Cars.Count; i++)
            if (!ReferenceEquals(Cars[i], car) && !Cars[i].Retired) list.Add(_neighbours[i]);
        return list;
    }

    private double Slipstream(RaceCar car)
    {
        foreach (var o in Cars)
        {
            if (ReferenceEquals(o, car) || o.Retired) continue;
            var ahead = Track.Ahead(car.State.S, o.State.S);
            if (ahead is > 6 and < 40 && Math.Abs(o.State.Offset - car.State.Offset) < 2.5 && o.State.VLong > 30) return 0.72;
        }
        return 1;
    }

    /// <summary>DRS from lap 2, on a straight, within a second of the car ahead.</summary>
    private bool DrsAllowed(RaceCar car)
    {
        if (car.LapsDone < 1 || Math.Abs(Track.CurvatureAt(car.State.S)) > 1 / 700.0) return false;
        var window = Math.Max(car.State.VLong, 20) * 1.0;
        foreach (var o in Cars)
        {
            if (ReferenceEquals(o, car) || o.Retired || o.Finished) continue;
            var ahead = Track.Ahead(car.State.S, o.State.S);
            if (ahead > 0 && ahead < window) return true;
        }
        return false;
    }

    private void Laps(RaceCar car, double before, uint tick)
    {
        var l = Track.Length;
        var after = car.State.S;
        var forward = before > 0.75 * l && after < 0.25 * l;
        var backward = before < 0.25 * l && after > 0.75 * l;
        if (backward)
        {
            car.Checkpoints = 0;
            return;
        }
        if (car.CrossedStart) car.Checkpoints |= 1 << Math.Min(Checkpoints - 1, (int)(after / l * Checkpoints));
        if (!forward) return;
        if (!car.CrossedStart)
        {
            car.CrossedStart = true;
            car.Checkpoints = 1;
            return;
        }
        if (car.Checkpoints != AllCheckpoints || car.Finished || car.Retired)
        {
            // A short cut or a reversed lap does not count.
            car.Checkpoints = 1;
            return;
        }

        var ms = (int)((tick + 1 - car.LapStartTick) * 1000L / TicksPerSecond);
        var best = car.BestLapMs;
        car.CompleteLap(ms);
        car.LapStartTick = tick + 1;
        car.Checkpoints = 1;
        if (_leaderLapTicks.Count < car.LapsDone) _leaderLapTicks.Add(tick + 1);
        var gap = (int)((tick + 1 - _leaderLapTicks[car.LapsDone - 1]) * 1000L / TicksPerSecond);
        _pendingLaps.Add(new(car.Slot, car.LapsDone, ms, gap, best is null || ms < best, tick + 1));

        if (car.LapsDone >= LapCount || LeaderFinishTick is not null)
        {
            car.Finish(tick + 1, ++_finishers);
            LeaderFinishTick ??= tick + 1;
            car.GhostUntil = uint.MaxValue;
        }
    }

    /// <summary>All four wheels past the kerb on the inside of a corner earns a warning; every third adds five seconds.</summary>
    private void TrackLimits(RaceCar car)
    {
        var s = car.State;
        var k = Track.CurvatureAt(s.S);
        var cutting = s.OffTrack && Math.Abs(s.Offset) > Track.HalfWidth + CarPhysics.KerbWidth + 0.5
            && Math.Abs(k) > 1 / 400.0 && Math.Sign(k) == Math.Sign(s.Offset) && s.VLong > 15;
        if (cutting && !car.WasOff && !car.BotControlled) car.Warn();
        car.WasOff = cutting;
    }

    public bool IsGhost(RaceCar car) =>
        car.Retired || car.Finished || car.LagGhost || Tick < car.GhostUntil || Phase != RacePhase.Racing || Tick - GoTick < StartGhostTicks;

    /// <summary>A player left the race: the car is parked and classified as retired.</summary>
    public void Withdraw(RaceCar car)
    {
        if (car.Finished || car.Retired) return;
        car.Retire("Retired");
        car.State.VLong = car.State.VLat = 0;
    }

    private void Contacts(uint tick)
    {
        const double radius = 1.05, half = 1.3;
        for (var a = 0; a < Cars.Count; a++)
        {
            var ca = Cars[a];
            if (IsGhost(ca)) continue;
            for (var b = a + 1; b < Cars.Count; b++)
            {
                var cb = Cars[b];
                if (IsGhost(cb)) continue;
                double dx0 = cb.State.X - ca.State.X, dz0 = cb.State.Z - ca.State.Z;
                if (dx0 * dx0 + dz0 * dz0 > 49) continue;
                // One on a bridge, one underneath.
                if (Math.Abs(Track.ElevationAt(ca.State.S) - Track.ElevationAt(cb.State.S)) > 2.5) continue;
                for (var ia = -1; ia <= 1; ia += 2)
                for (var ib = -1; ib <= 1; ib += 2)
                {
                    double ax = ca.State.X + Math.Cos(ca.State.Heading) * half * ia, az = ca.State.Z + Math.Sin(ca.State.Heading) * half * ia;
                    double bx = cb.State.X + Math.Cos(cb.State.Heading) * half * ib, bz = cb.State.Z + Math.Sin(cb.State.Heading) * half * ib;
                    double dx = bx - ax, dz = bz - az;
                    var d = Math.Sqrt(dx * dx + dz * dz);
                    if (d >= 2 * radius || d < 1e-6) continue;
                    double nx = dx / d, nz = dz / d, push = (2 * radius - d) / 2;
                    ca.State.X -= nx * push; ca.State.Z -= nz * push;
                    cb.State.X += nx * push; cb.State.Z += nz * push;
                    var (vax, vaz) = World(ca.State);
                    var (vbx, vbz) = World(cb.State);
                    var closing = (vax - vbx) * nx + (vaz - vbz) * nz;
                    if (closing > 0)
                    {
                        var j = closing * 1.3 / 2;
                        SetWorld(ref ca.State, vax - j * nx, vaz - j * nz);
                        SetWorld(ref cb.State, vbx + j * nx, vbz + j * nz);
                    }
                }
            }
        }
    }

    private static (double X, double Z) World(in CarState c)
    {
        double fx = Math.Cos(c.Heading), fz = Math.Sin(c.Heading);
        return (c.VLong * fx - c.VLat * fz, c.VLong * fz + c.VLat * fx);
    }

    private static void SetWorld(ref CarState c, double wx, double wz)
    {
        double fx = Math.Cos(c.Heading), fz = Math.Sin(c.Heading);
        c.VLong = wx * fx + wz * fz;
        c.VLat = -wx * fz + wz * fx;
    }

    private void UpdateRanks()
    {
        var order = Cars
            .OrderBy(c => c.Retired ? 2 : c.Finished ? 0 : 1)
            .ThenBy(c => c.Finished ? c.FinishOrder : 0)
            .ThenByDescending(Distance)
            .ToList();
        for (var i = 0; i < order.Count; i++) order[i].Rank = i + 1;
    }

    private void Keyframe(uint sinceGo)
    {
        var frame = new int[1 + Cars.Count * 4];
        frame[0] = (int)(sinceGo / TicksPerSecond);
        for (var i = 0; i < Cars.Count; i++)
        {
            var c = Cars[i];
            frame[1 + i * 4] = c.Slot;
            frame[2 + i * 4] = (int)Math.Round(c.State.X * 10);
            frame[3 + i * 4] = (int)Math.Round(c.State.Z * 10);
            frame[4 + i * 4] = (int)Math.Round(Distance(c) * 10);
        }
        _keyframes.Add(frame);
    }

    public CarStateDto ToDto(RaceCar c)
    {
        var flags = CarFlags.None;
        if (c.Kind == CarKind.Bot) flags |= CarFlags.IsBot;
        if (c.Kind == CarKind.Human && c.StandIn) flags |= CarFlags.AiStandIn;
        if (IsGhost(c)) flags |= CarFlags.Ghost;
        if (c.Finished) flags |= CarFlags.Finished;
        if (c.Retired) flags |= CarFlags.Dnf;
        if (c.State.OffTrack) flags |= CarFlags.OffTrack;
        if (c.Drs) flags |= CarFlags.DrsActive;
        var s = c.State;
        return new((byte)c.Slot, c.AckSeq, Quantization.ToCm(s.X), Quantization.ToCm(s.Z), Quantization.ToYawCentideg(s.Heading),
            Quantization.ToDm(s.VLong), Quantization.ToShortCm(s.Offset), (float)(s.S / Track.Length),
            (byte)Math.Min(255, c.LapsDone), (byte)(1 + Math.Min(2, (int)(s.S / Track.Length * 3))), (byte)c.Rank, flags,
            Quantization.ToShortCm(s.VLat));
    }

    /// <summary>Final order: finishers by laps then time with penalties, then the rest by distance.</summary>
    public IReadOnlyList<ClassifiedCar> Classify()
    {
        var winner = Cars.Where(c => c.Finished).MaxBy(c => c.LapsDone)?.LapsDone ?? Cars.Max(c => c.LapsDone);
        long? Total(RaceCar c) => c.Finished ? (c.FinishTick - GoTick) * 1000L / TicksPerSecond + c.PenaltySeconds * 1000L : null;
        var order = Cars
            .OrderBy(c => c.Retired ? 2 : c.Finished ? 0 : 1)
            .ThenByDescending(c => c.LapsDone)
            .ThenBy(c => Total(c) ?? long.MaxValue)
            .ThenByDescending(Distance)
            .ToList();
        var leaderTime = order.Count > 0 ? Total(order[0]) : null;
        return order.Select((c, i) =>
        {
            var total = Total(c);
            var behind = winner - c.LapsDone;
            var status = c.Retired ? c.RetiredReason ?? "Retired"
                : !c.Finished ? "Not finished"
                : behind > 0 ? $"+{behind} lap{(behind == 1 ? "" : "s")}" : "Finished";
            long? gap = c.Finished && behind == 0 && leaderTime is { } lt && total is { } t ? t - lt : null;
            return new ClassifiedCar(i + 1, c, total, gap, status);
        }).ToList();
    }
}

public sealed record ClassifiedCar(int Position, RaceCar Car, long? TotalMs, long? GapMs, string Status);
