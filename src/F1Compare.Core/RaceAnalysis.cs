namespace F1Compare.Core;

[Flags]
public enum LapFlags { None = 0, Opening = 1, PitIn = 2, PitOut = 4, Neutralised = 8 }

public readonly record struct PaceLap(int Lap, int Ms, LapFlags Flags);

/// <summary>The last time the lead changed hands, measured at the end of each lap.</summary>
public sealed record LeadChange(int Lap, int TotalLaps, string FromDriverId, string ToDriverId);

public static class RaceAnalysis
{
    /// <summary>A lap this much slower than the race median is treated as neutralised when no official record exists.</summary>
    private const double SlowLapRatio = 1.18;

    /// <summary>A lap this much slower than the race median includes time stopped under a red flag.</summary>
    private const double StoppageRatio = 2.5;

    public static double Median(IEnumerable<int> values)
    {
        var sorted = values.Order().ToArray();
        if (sorted.Length == 0) return double.NaN;
        var mid = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2.0;
    }

    /// <summary>Finds runs of laps where the whole field was slow. Used before 2023, when there is no race-control feed.</summary>
    public static List<Neutralisation> InferSlowLaps(IReadOnlyCollection<RaceEntry> entries)
    {
        var byLap = entries.SelectMany(e => e.Laps).GroupBy(l => l.Number)
            .Select(g => (Lap: g.Key, Ms: Median(g.Select(l => l.Ms)))).OrderBy(x => x.Lap).ToList();
        if (byLap.Count == 0) return [];

        var typical = Median(byLap.Select(x => (int)x.Ms));
        var result = new List<Neutralisation>();
        foreach (var (lap, ms) in byLap.Where(x => x.Lap > 1 && x.Ms > typical * SlowLapRatio))
        {
            var kind = ms > typical * StoppageRatio ? NeutralisationKind.RedFlag : NeutralisationKind.SlowLaps;
            if (result.LastOrDefault() is { } last && last.EndLap == lap - 1 && last.Kind == kind) last.EndLap = lap;
            else result.Add(new() { Kind = kind, StartLap = lap, EndLap = lap });
        }
        return result;
    }

    public static IReadOnlyList<PaceLap> FlagLaps(RaceEntry entry, IReadOnlyCollection<Neutralisation> neutralisations)
    {
        var pitLaps = entry.PitStops.Select(p => p.Lap).ToHashSet();
        return entry.Laps.Select(l =>
        {
            var flags = LapFlags.None;
            if (l.Number == 1) flags |= LapFlags.Opening;
            if (pitLaps.Contains(l.Number)) flags |= LapFlags.PitIn;
            if (pitLaps.Contains(l.Number - 1)) flags |= LapFlags.PitOut;
            if (neutralisations.Any(n => n.Covers(l.Number))) flags |= LapFlags.Neutralised;
            return new PaceLap(l.Number, l.Ms, flags);
        }).ToList();
    }

    /// <summary>Median of each lap across every car that ran it cleanly.</summary>
    public static IReadOnlyList<PaceLap> FieldMedian(
        IReadOnlyCollection<RaceEntry> entries, IReadOnlyCollection<Neutralisation> neutralisations) =>
        entries.SelectMany(e => FlagLaps(e, neutralisations))
            .GroupBy(l => l.Lap).OrderBy(g => g.Key)
            .Select(g =>
            {
                // Neutralised and opening laps apply to every car, so those laps keep their flag.
                var clean = g.Where(l => l.Flags == LapFlags.None).ToList();
                var source = clean.Count > 0 ? clean : g.ToList();
                return new PaceLap(g.Key, (int)Median(source.Select(l => l.Ms)),
                    clean.Count > 0 ? LapFlags.None : source.Aggregate(LapFlags.None, (f, l) => f | l.Flags));
            }).ToList();

    /// <summary>
    /// Elapsed time at the end of each lap. Red-flag stoppages are replaced by a typical lap so
    /// seasons can be compared; the array stops at the first missing lap.
    /// </summary>
    public static IReadOnlyList<long> CumulativeMs(RaceEntry entry, double typicalLapMs)
    {
        var result = new List<long>(entry.Laps.Count);
        long total = 0;
        foreach (var lap in entry.Laps.OrderBy(l => l.Number))
        {
            if (lap.Number != result.Count + 1) break;
            total += lap.Ms > typicalLapMs * StoppageRatio ? (long)typicalLapMs : lap.Ms;
            result.Add(total);
        }
        return result;
    }

    public static LeadChange? LastLeadChange(IReadOnlyCollection<RaceEntry> entries)
    {
        var leaders = entries.SelectMany(e => e.Laps.Where(l => l.Position == 1).Select(l => (l.Number, e.DriverId)))
            .OrderBy(x => x.Number).ToList();
        for (var i = leaders.Count - 1; i > 0; i--)
        {
            if (leaders[i].DriverId != leaders[i - 1].DriverId)
                return new(leaders[i].Number, leaders[^1].Number, leaders[i - 1].DriverId, leaders[i].DriverId);
        }
        return null;
    }

    /// <summary>Stints implied by pit stops, for seasons without tyre data.</summary>
    public static List<TyreStint> StintsFromStops(RaceEntry entry)
    {
        var stints = new List<TyreStint>();
        var start = 1;
        foreach (var lap in entry.PitStops.Select(p => p.Lap).Where(l => l < entry.LapsCompleted).Distinct().Order())
        {
            stints.Add(new() { StartLap = start, EndLap = lap, Compound = "UNKNOWN" });
            start = lap + 1;
        }
        if (start <= entry.LapsCompleted) stints.Add(new() { StartLap = start, EndLap = entry.LapsCompleted, Compound = "UNKNOWN" });
        return stints;
    }
}
