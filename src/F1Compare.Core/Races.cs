namespace F1Compare.Core;

/// <summary>A race that has been run, with its winner. One row per race since 1950.</summary>
public class Race
{
    /// <summary>season * 100 + round.</summary>
    public int Id { get; set; }
    public int Season { get; set; }
    public int Round { get; set; }
    public required string CircuitSlug { get; set; }
    public required string Name { get; set; }
    public DateOnly Date { get; set; }
    public required string WinnerName { get; set; }
    public required string WinnerTeam { get; set; }
    public long? WinnerTimeMs { get; set; }

    public static int MakeId(int season, int round) => season * 100 + round;
}

/// <summary>Marks a race whose full data is stored, and what each source returned.</summary>
public class RaceDetail
{
    public int RaceId { get; set; }
    public DateTime SyncedAtUtc { get; set; }
    public OpenF1Status OpenF1 { get; set; }
    public List<Neutralisation> Neutralisations { get; set; } = [];
}

public enum OpenF1Status
{
    /// <summary>Season is before OpenF1 coverage (2023).</summary>
    NotCovered,
    Loaded,
    /// <summary>Temporarily unavailable; retried on a later request.</summary>
    Failed
}

/// <summary>One driver's race. Lap, stop and stint lists are stored as JSON.</summary>
public class RaceEntry
{
    public int RaceId { get; set; }
    /// <summary>Order in the classification, starting at 1.</summary>
    public int Order { get; set; }
    public required string DriverId { get; set; }
    public required string DriverName { get; set; }
    public required string Code { get; set; }
    public required string Team { get; set; }
    public int CarNumber { get; set; }
    public int Grid { get; set; }
    public int LapsCompleted { get; set; }
    public required string PositionText { get; set; }
    public required string Status { get; set; }
    public long? TimeMs { get; set; }
    public List<LapRecord> Laps { get; set; } = [];
    public List<PitStop> PitStops { get; set; } = [];
    public List<TyreStint> Stints { get; set; } = [];
}

public class LapRecord
{
    public int Number { get; set; }
    public int Ms { get; set; }
    public int Position { get; set; }
    public int? Sector1Ms { get; set; }
    public int? Sector2Ms { get; set; }
    public int? Sector3Ms { get; set; }
}

public class PitStop
{
    public int Lap { get; set; }
    public int DurationMs { get; set; }
}

public class TyreStint
{
    public int StartLap { get; set; }
    public int EndLap { get; set; }
    public required string Compound { get; set; }
    public int AgeAtStart { get; set; }
}

/// <summary>Laps run behind a safety car, under VSC, or interrupted by a red flag.</summary>
public class Neutralisation
{
    public NeutralisationKind Kind { get; set; }
    public int StartLap { get; set; }
    public int EndLap { get; set; }

    public bool Covers(int lap) => lap >= StartLap && lap <= EndLap;
}

public enum NeutralisationKind { SafetyCar, VirtualSafetyCar, RedFlag, SlowLaps }
