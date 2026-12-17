namespace F1Compare.Core;

/// <param name="GapMs">Time behind the winner; null when lapped or unclassified by time.</param>
/// <param name="IntervalMs">Time behind the car one place ahead.</param>
public sealed record Finisher(
    int Position, string DriverId, string Name, string Code, string Team, int Grid,
    long? GapMs, long? IntervalMs, string GapText);

public static class FinishGaps
{
    public static IReadOnlyList<Finisher> Top(IEnumerable<RaceEntry> entries, int count = 5)
    {
        var ordered = entries.OrderBy(e => e.Order).Take(count).ToList();
        if (ordered.Count == 0) return [];

        var winner = ordered[0];
        var result = new List<Finisher>(ordered.Count);
        long? previous = null;
        foreach (var e in ordered)
        {
            // A time is only a finishing gap if the car covered the same number of laps.
            long? gap = e == winner ? 0
                : e.TimeMs is { } t && winner.TimeMs is { } w && e.LapsCompleted == winner.LapsCompleted && t >= w ? t - w
                : null;
            var down = winner.LapsCompleted - e.LapsCompleted;
            var text = e == winner ? (winner.TimeMs is { } total ? LapTime.Format(total) : "Winner")
                : gap is { } g ? LapTime.FormatGap(g)
                : !int.TryParse(e.PositionText, out _) ? e.Status
                : down > 0 ? $"+{down} {(down == 1 ? "lap" : "laps")}"
                : "No time";
            result.Add(new(e.Order, e.DriverId, e.DriverName, e.Code, e.Team, e.Grid, gap, gap - previous, text));
            previous = gap;
        }
        return result;
    }
}
