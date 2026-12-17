using F1Compare.Core;
using F1Compare.Infrastructure;

namespace F1Compare.Tests;

public class CoreTests
{
    private static RaceEntry Entry(int order, string id, long? timeMs, int laps = 3, string? position = null, params int[] lapMs) => new()
    {
        Order = order, DriverId = id, DriverName = id, Code = id, Team = "T", PositionText = position ?? $"{order}", Status = "Retired",
        TimeMs = timeMs, LapsCompleted = laps,
        Laps = lapMs.Select((ms, i) => new LapRecord { Number = i + 1, Ms = ms, Position = order }).ToList()
    };

    [Theory]
    [InlineData("1:23.226", 83_226)]
    [InlineData("38.875", 38_875)]
    [InlineData("2:51:17.400", 10_277_400)]
    [InlineData("21:34.5", 1_294_500)]
    [InlineData("", null)]
    [InlineData("abc", null)]
    public void Lap_times_parse(string text, int? expected) => Assert.Equal(expected, LapTime.Parse(text));

    [Theory]
    [InlineData(83_226, "1:23.226")]
    [InlineData(10_277_400, "2:51:17.400")]
    [InlineData(10, "0.010")]
    public void Lap_times_format(long ms, string expected) => Assert.Equal(expected, LapTime.Format(ms));

    [Fact]
    public void Gaps_and_intervals_use_classified_times()
    {
        var top = FinishGaps.Top([Entry(1, "a", 1000), Entry(2, "b", 1010), Entry(3, "c", 1100)]);
        Assert.Equal([0, 10, 100], top.Select(f => f.GapMs!.Value));
        Assert.Equal(90, top[2].IntervalMs);
        Assert.Equal("+0.010", top[1].GapText);
    }

    [Fact]
    public void Lapped_and_retired_cars_have_no_gap()
    {
        var top = FinishGaps.Top([Entry(1, "a", 1000), Entry(2, "b", 1200, laps: 2), Entry(3, "c", null, laps: 1, position: "R")]);
        Assert.Null(top[1].GapMs);
        Assert.Equal("+1 lap", top[1].GapText);
        Assert.Equal("Retired", top[2].GapText);
    }

    [Theory]
    [InlineData("2024", true, 2024, null)]
    [InlineData("2020.5", true, 2020, 5)]
    [InlineData("1949", false, 0, null)]
    [InlineData("2020.x", false, 0, null)]
    [InlineData("-2020", false, 0, null)]
    public void Race_tokens_parse(string text, bool ok, int season, int? round)
    {
        Assert.Equal(ok, RaceToken.TryParse(text, out var token));
        if (ok) Assert.Equal(new RaceToken(season, round), token);
    }

    [Fact]
    public void Pit_and_slow_laps_are_flagged()
    {
        var e = Entry(1, "a", 1, 6, null, 95, 90, 92, 110, 90, 90);
        e.PitStops.Add(new() { Lap = 3 });
        var flags = RaceAnalysis.FlagLaps(e, [new() { StartLap = 5, EndLap = 5 }]).Select(l => l.Flags);
        Assert.Equal([LapFlags.Opening, LapFlags.None, LapFlags.PitIn, LapFlags.PitOut, LapFlags.Neutralised, LapFlags.None], flags);
    }

    [Fact]
    public void Slow_field_laps_are_inferred_as_neutralised()
    {
        int[] laps = [100, 90, 90, 130, 131, 90, 900, 90, 90];
        var found = RaceAnalysis.InferSlowLaps([Entry(1, "a", 1, 9, null, laps), Entry(2, "b", 1, 9, null, laps)]);
        Assert.Equal([(NeutralisationKind.SlowLaps, 4, 5), (NeutralisationKind.RedFlag, 7, 7)], found.Select(n => (n.Kind, n.StartLap, n.EndLap)));
    }

    [Fact]
    public void Cumulative_time_leaves_out_stoppages_and_ends_at_a_gap()
    {
        var e = Entry(1, "a", 1, 5, null, 100, 100, 1500, 100, 100);
        e.Laps.RemoveAt(4);
        e.Laps.Add(new() { Number = 6, Ms = 100 });
        Assert.Equal([100, 200, 300, 400], RaceAnalysis.CumulativeMs(e, 100));
    }

    [Fact]
    public void Last_lead_change_is_found()
    {
        RaceEntry a = Entry(1, "a", 1), b = Entry(2, "b", 1);
        a.Laps = [.. new[] { 1, 2, 2, 1 }.Select((p, i) => new LapRecord { Number = i + 1, Position = p })];
        b.Laps = [.. new[] { 2, 1, 1, 2 }.Select((p, i) => new LapRecord { Number = i + 1, Position = p })];
        Assert.Equal(new LeadChange(4, 4, "b", "a"), RaceAnalysis.LastLeadChange([a, b]));
    }

    [Fact]
    public void Race_control_messages_become_lap_ranges()
    {
        // Shape of the 2023 Australian GP, which had every kind of interruption.
        var found = OpenF1Client.ParseNeutralisations(
        [
            (1, "SAFETY CAR DEPLOYED"), (3, "SAFETY CAR IN THIS LAP"), (7, "SAFETY CAR DEPLOYED"), (8, "RED FLAG"),
            (9, "RACE WILL RESUME AT 15:33"), (9, "STANDING START PROCEDURE"), (18, "VIRTUAL SAFETY CAR DEPLOYED"),
            (19, "VIRTUAL SAFETY CAR ENDING"), (58, "CHEQUERED FLAG"), (58, "RED FLAG")
        ], 58);
        Assert.Equal(
            [(NeutralisationKind.SafetyCar, 1, 3), (NeutralisationKind.SafetyCar, 7, 8), (NeutralisationKind.RedFlag, 8, 9), (NeutralisationKind.VirtualSafetyCar, 18, 19)],
            found.Select(n => (n.Kind, n.StartLap, n.EndLap)));
    }

    [Fact]
    public void A_driver_classified_twice_can_be_compared()
    {
        var race = new Race { Season = 1951, Round = 7, CircuitSlug = "monza", Name = "Italian Grand Prix", WinnerName = "a", WinnerTeam = "T" };
        var built = ComparisonBuilder.Build(race, "1951", "1951", null, new(), [Entry(1, "a", 1000), Entry(2, "b", 1500), Entry(3, "a", null, laps: 1, position: "R")]);
        Assert.Equal(3, built.Finishers.Count);
        Assert.False(built.Coverage.Laps);
    }

    [Fact]
    public void Alignment_recovers_a_known_transform()
    {
        const string path = "M 0 0 L 400 0 C 480 0 480 120 400 120 L 250 120 L 250 300 L 0 260 Z";
        var target = LayoutGeometry.Sample(path);
        var moved = target.Select(new Similarity(0.8, 0.05, 40, 25).Apply).ToList();
        var back = LayoutGeometry.Align(moved, target);
        Assert.All(moved.Zip(target), p => Assert.True(Math.Sqrt(Pt.Dist2(back.Apply(p.First), p.Second)) < 3));
        Assert.Empty(LayoutGeometry.ChangedRuns(moved.Select(back.Apply).ToList(), target, 9));
    }
}
