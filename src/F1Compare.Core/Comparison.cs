namespace F1Compare.Core;

/// <summary>Everything the compare page shows, computed once per selection and cached.</summary>
public sealed record Comparison(string TrackSlug, string TrackName, IReadOnlyList<SeasonRace> Races);

public sealed record SeasonRace(
    string Token, string Label, int Season, int Round, string RaceName, DateOnly Date, string? LayoutId,
    int Laps, int Classified, DataCoverage Coverage,
    IReadOnlyList<Finisher> Finishers,
    RaceFigures Figures,
    LeadChange? LastLeadChange, string? LeadTakenBy, string? LeadTakenFrom,
    IReadOnlyList<Neutralisation> Neutralisations,
    IReadOnlyList<PaceLap> WinnerPace, IReadOnlyList<PaceLap> FieldPace,
    IReadOnlyList<DriverTrace> Traces,
    IReadOnlyList<DriverStints> Stints,
    IReadOnlyList<SectorBest> Sectors);

/// <param name="OfficialNeutralisations">True when safety-car laps come from race control rather than slow lap times.</param>
public sealed record DataCoverage(bool Laps, bool PitStops, bool Tyres, bool Sectors, bool OfficialNeutralisations, bool OpenF1Failed);

public sealed record RaceFigures(
    long? WinnerTimeMs, int? WinnerMedianMs, int? FieldMedianMs, int? FastestLapMs, string? FastestLapBy,
    int? PitStops, int? MedianStopMs, int NeutralisedLaps);

public sealed record DriverTrace(string DriverId, string Name, string Code, int Position, IReadOnlyList<long> CumulativeMs);

public sealed record DriverStints(string Name, string Code, int Position, int Laps, IReadOnlyList<TyreStint> Stints, IReadOnlyList<PitStop> Stops);

public sealed record SectorBest(int Sector, int Ms, string Driver);

public static class ComparisonBuilder
{
    public static SeasonRace Build(Race race, string token, string label, string? layoutId, RaceDetail detail, IReadOnlyList<RaceEntry> entries)
    {
        var ordered = entries.OrderBy(e => e.Order).ToList();
        var winner = ordered[0];
        // Drivers could share cars in the 1950s, so one driver may be classified more than once.
        var names = ordered.DistinctBy(e => e.DriverId).ToDictionary(e => e.DriverId, e => e.DriverName);
        var hasLaps = ordered.Any(e => e.Laps.Count > 0);
        var hasStops = ordered.Any(e => e.PitStops.Count > 0);
        var hasTyres = ordered.Any(e => e.Stints.Count > 0);
        var official = detail.OpenF1 == OpenF1Status.Loaded;
        var neutral = official ? detail.Neutralisations : RaceAnalysis.InferSlowLaps(ordered);

        var winnerPace = RaceAnalysis.FlagLaps(winner, neutral);
        var fieldPace = RaceAnalysis.FieldMedian(ordered, neutral);
        var allLaps = ordered.SelectMany(e => e.Laps.Select(l => (Lap: l, e.DriverName))).ToList();
        var fastest = allLaps.Count > 0 ? allLaps.MinBy(x => x.Lap.Ms) : default;
        var typical = RaceAnalysis.Median(allLaps.Select(x => x.Lap.Ms));
        var leadChange = RaceAnalysis.LastLeadChange(ordered);
        var top = ordered.Take(5).ToList();

        return new(
            token, label, race.Season, race.Round, race.Name, race.Date, layoutId,
            winner.LapsCompleted, ordered.Count(e => int.TryParse(e.PositionText, out _)),
            new(hasLaps, hasStops, hasTyres, allLaps.Any(x => x.Lap.Sector1Ms is not null), official, detail.OpenF1 == OpenF1Status.Failed),
            FinishGaps.Top(ordered),
            new(winner.TimeMs, CleanMedian(winnerPace), CleanMedian(fieldPace), fastest.Lap?.Ms, fastest.DriverName,
                hasStops ? ordered.Sum(e => e.PitStops.Count) : null, MedianStop(ordered),
                neutral.SelectMany(n => Enumerable.Range(n.StartLap, n.EndLap - n.StartLap + 1)).Distinct().Count()),
            leadChange, leadChange is null ? null : names[leadChange.ToDriverId], leadChange is null ? null : names[leadChange.FromDriverId],
            neutral, winnerPace, fieldPace,
            hasLaps ? top.Select(e => new DriverTrace(e.DriverId, e.DriverName, e.Code, e.Order, RaceAnalysis.CumulativeMs(e, typical))).ToList() : [],
            hasStops || hasTyres
                ? top.Select(e => new DriverStints(e.DriverName, e.Code, e.Order, e.LapsCompleted,
                    e.Stints.Count > 0 ? e.Stints : RaceAnalysis.StintsFromStops(e), e.PitStops)).ToList()
                : [],
            BestSectors(ordered));
    }

    private static int? CleanMedian(IReadOnlyList<PaceLap> laps)
    {
        var clean = laps.Where(l => l.Flags == LapFlags.None).Select(l => l.Ms).ToList();
        return clean.Count == 0 ? null : (int)RaceAnalysis.Median(clean);
    }

    /// <summary>Stops over a minute are repairs or red-flag waits, not pit work.</summary>
    private static int? MedianStop(IEnumerable<RaceEntry> entries)
    {
        var stops = entries.SelectMany(e => e.PitStops).Select(p => p.DurationMs).Where(ms => ms is > 0 and < 60_000).ToList();
        return stops.Count == 0 ? null : (int)RaceAnalysis.Median(stops);
    }

    private static List<SectorBest> BestSectors(IReadOnlyList<RaceEntry> entries)
    {
        var result = new List<SectorBest>();
        Func<LapRecord, int?>[] sectors = [l => l.Sector1Ms, l => l.Sector2Ms, l => l.Sector3Ms];
        for (var i = 0; i < sectors.Length; i++)
        {
            var best = entries.SelectMany(e => e.Laps.Select(l => (Ms: sectors[i](l), e.DriverName)))
                .Where(x => x.Ms is > 0).OrderBy(x => x.Ms).FirstOrDefault();
            if (best.Ms is { } ms) result.Add(new(i + 1, ms, best.DriverName));
        }
        return result;
    }
}
