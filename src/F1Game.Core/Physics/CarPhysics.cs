using F1Game.Core.Track;

namespace F1Game.Core.Physics;

public enum PhysicsPreset { ArcadeSim, Arcade }

/// <summary>A car's physical state. Heading 0 points along +x; forward is (cos h, sin h), right is (-sin h, cos h).</summary>
public struct CarState
{
    public double X, Z, Heading;
    /// <summary>Speed along the car's nose, m/s (negative when reversing).</summary>
    public double VLong;
    /// <summary>Sideways slide, m/s, positive to the right.</summary>
    public double VLat;
    public int Seg;
    public double S, Offset;
    /// <summary>Laps completed; tyres lose a little grip with each.</summary>
    public int TyreLaps;
    public bool OffTrack, HitWall;
}

public readonly record struct CarInput(double Steer, double Throttle, double Brake)
{
    public static readonly CarInput None = new(0, 0, 0);
}

/// <summary>Tuning for one preset. Values are per unit mass (accelerations).</summary>
public sealed record PhysicsParams(
    double MaxDrive, double PowerPerMass, double DragK, double Rolling,
    double BrakeBase, double BrakeAero, double GripBase, double GripAero,
    double Wheelbase, double SteerMax, double SteerFalloff, double YawOverGrip)
{
    public static PhysicsParams For(PhysicsPreset preset) => preset switch
    {
        PhysicsPreset.Arcade => new(14, 1000, 0.0012, 0.15, 21, 0.0045, 20, 0.0055, 3.6, 0.42, 22, 1.1),
        _ => new(13, 940, 0.0012, 0.15, 18, 0.004, 16, 0.0045, 3.6, 0.38, 25, 1.12)
    };
}

/// <summary>
/// Arcade-sim car model run at a fixed 60 Hz. Mirrored line for line by wwwroot/game/physics.js
/// for client-side prediction, so change both together.
/// </summary>
public static class CarPhysics
{
    public const double Dt = 1.0 / 60;
    public const double KerbWidth = 1.2;
    public const double CarHalfWidth = 1.0;
    public const double Gravity = 9.81;

    /// <param name="dragMul">Below 1 in a slipstream or with DRS open.</param>
    /// <param name="skill">Grip and power factor; 1 for humans, a little less for slower bots.</param>
    public static void Step(ref CarState c, in CarInput input, TrackModel track, PhysicsParams p, double dragMul, double skill)
    {
        var steer = Math.Clamp(input.Steer, -1, 1);
        var throttle = Math.Clamp(input.Throttle, 0, 1);
        var brake = Math.Clamp(input.Brake, 0, 1);

        // Surface under the car decides grip and extra drag.
        var edge = Math.Abs(c.Offset) - track.HalfWidth;
        double surface = 1, rough = 0;
        if (edge > KerbWidth) { surface = 0.55; rough = 3; }
        else if (edge > 0) surface = 0.92;
        c.OffTrack = edge > KerbWidth;
        var wear = 1 - Math.Min(0.06, 0.003 * c.TyreLaps);
        var grip = surface * wear * skill;

        var v = c.VLong;
        var speed = Math.Abs(v);
        var latLimit = grip * (p.GripBase + p.GripAero * v * v);

        // Longitudinal: drive, drag, brakes; brake to a stop then reverse slowly.
        if (v < 0 || (v < 0.3 && brake > 0.5 && throttle < 0.05))
        {
            v += throttle * 10 * Dt;
            if (brake > 0) v = Math.Max(-8 * brake, v - 5 * brake * Dt);
            else if (throttle == 0) v = Math.Min(0, v + 3 * Dt);
        }
        else
        {
            var drive = throttle * Math.Min(p.MaxDrive, p.PowerPerMass / Math.Max(v, 5)) * (0.97 + 0.03 * skill);
            var drag = p.DragK * dragMul * v * v + p.Rolling + rough;
            var braking = brake * (p.BrakeBase + p.BrakeAero * v * v) * surface;
            var climb = Gravity * track.SlopeAt(c.Seg);
            v = Math.Max(0, v + (drive - drag - braking - climb) * Dt);
        }

        // Steering: kinematic yaw, capped a little above what the tyres can hold, so the limit slides gently.
        var angle = steer * p.SteerMax / (1 + speed / p.SteerFalloff);
        var yaw = v * Math.Tan(angle) / p.Wheelbase;
        var yawMax = latLimit * p.YawOverGrip / Math.Max(speed, 1);
        yaw = Math.Clamp(yaw, -yawMax, yawMax);
        var turn = yaw * Dt;
        c.Heading += turn;
        if (c.Heading > Math.PI) c.Heading -= 2 * Math.PI;
        else if (c.Heading < -Math.PI) c.Heading += 2 * Math.PI;

        // Keep world velocity through the turn, then let the tyres pull the slide back.
        double cos = Math.Cos(turn), sin = Math.Sin(turn);
        var vLong = v * cos + c.VLat * sin;
        var vLat = -v * sin + c.VLat * cos;
        var hold = latLimit * Dt;
        var slide = Math.Abs(vLat);
        vLat = slide <= hold ? 0 : vLat - Math.Sign(vLat) * hold;
        if (slide > 0.5 && vLong > 0) vLong = Math.Max(0, vLong - 0.4 * Math.Min(slide, 10) * Dt);
        c.VLong = vLong;
        c.VLat = vLat;

        double fx = Math.Cos(c.Heading), fz = Math.Sin(c.Heading);
        double wx = vLong * fx - vLat * fz, wz = vLong * fz + vLat * fx;
        c.X += wx * Dt;
        c.Z += wz * Dt;

        var pos = track.Locate(c.X, c.Z, c.Seg);
        c.HitWall = false;
        var runoff = track.RunoffAt(pos);
        if (runoff >= 0)
        {
            var limit = track.HalfWidth + runoff - CarHalfWidth;
            if (Math.Abs(pos.Offset) > limit)
            {
                // Push back inside the barrier, kill the speed into it and scrub some along it.
                var side = Math.Sign(pos.Offset);
                double nx = -track.Tz[pos.Seg] * side, nz = track.Tx[pos.Seg] * side;
                var push = Math.Abs(pos.Offset) - limit;
                c.X -= nx * push;
                c.Z -= nz * push;
                var into = wx * nx + wz * nz;
                if (into > 0)
                {
                    wx -= into * 1.25 * nx;
                    wz -= into * 1.25 * nz;
                }
                wx *= 0.985;
                wz *= 0.985;
                c.VLong = wx * fx + wz * fz;
                c.VLat = -wx * fz + wz * fx;
                c.HitWall = true;
                pos = track.Locate(c.X, c.Z, pos.Seg);
            }
        }
        c.Seg = pos.Seg;
        c.S = pos.S;
        c.Offset = pos.Offset;
    }

    /// <summary>Puts a car back on the centreline at its current distance, stopped.</summary>
    public static void Reset(ref CarState c, TrackModel track)
    {
        var (x, z, h) = track.PointAt(c.S, 0);
        c.X = x;
        c.Z = z;
        c.Heading = h;
        c.VLong = c.VLat = 0;
        var pos = track.Locate(x, z, c.Seg);
        c.Seg = pos.Seg;
        c.S = pos.S;
        c.Offset = pos.Offset;
    }
}
