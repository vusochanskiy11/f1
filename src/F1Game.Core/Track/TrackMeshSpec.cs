namespace F1Game.Core.Track;

/// <summary>
/// Everything a client needs to build the 3D map and to predict its own car on it. Server and
/// client both derive the physics track from these exact numbers.
/// </summary>
/// <param name="Center">Centreline as x,z pairs in metres, evenly spaced, closed (last joins first).</param>
/// <param name="RunoffLeft">Metres from the track edge to the barrier on the left; -1 where there is no barrier.</param>
/// <param name="Kerbs">Point index ranges [from, to] that get kerbs on both edges.</param>
/// <param name="Sectors">First point index of sectors 2 and 3.</param>
/// <param name="Bounds">minX, minZ, maxX, maxZ.</param>
public sealed record TrackMeshSpec(
    int Version,
    string Hash,
    string Slug,
    string LayoutId,
    string Name,
    string Seasons,
    double LengthM,
    double HalfWidthM,
    double[] Center,
    double[] RunoffLeft,
    double[] RunoffRight,
    int[][] Kerbs,
    int[] Sectors,
    GridSlotSpec[] Grid,
    DecorSpec[] Decor,
    double[] Bounds,
    int? AltitudeM);

/// <param name="Yaw">Heading in radians; forward is (cos yaw, sin yaw) in the x-z plane.</param>
public sealed record GridSlotSpec(double X, double Z, double Yaw);

/// <param name="Kind">gantry, stand or tree.</param>
public sealed record DecorSpec(string Kind, double X, double Z, double Yaw, double Size);
