using System.Globalization;
using System.Text;
using System.Text.Json;
using F1Game.Core.Race;
using Microsoft.EntityFrameworkCore;

namespace F1Game.Infrastructure;

/// <summary>Saves finished races and writes their exports.</summary>
public sealed class ResultStore(IDbContextFactory<GameDbContext> factory)
{
    public static SavedRace FromSimulation(Guid id, string roomCode, RaceSimulation sim, GridSet grid, DateTime startedUtc)
    {
        var spec = sim.Track.Spec;
        return new SavedRace
        {
            Id = id,
            RoomCode = roomCode,
            TrackSlug = spec.Slug,
            LayoutId = spec.LayoutId,
            TrackName = spec.Name,
            LayoutSeasons = spec.Seasons,
            Season = grid.Season,
            RaceName = grid.RaceName,
            GridNote = grid.Note,
            LapCount = sim.LapCount,
            Preset = sim.Preset.ToString(),
            LengthM = sim.Track.Length,
            StartedUtc = startedUtc,
            FinishedUtc = DateTime.UtcNow,
            KeyframesJson = JsonSerializer.Serialize(sim.Keyframes),
            Entries = sim.Classify().Select(c =>
            {
                var car = c.Car;
                var best = car.BestLapMs;
                return new SavedEntry
                {
                    Position = c.Position,
                    Slot = car.Slot,
                    Code = car.Driver.Code,
                    Name = car.Driver.Name,
                    Team = car.Driver.Team,
                    TeamColor = car.Driver.TeamColor,
                    Number = car.Driver.Number,
                    Kind = car.Kind.ToString(),
                    Nickname = car.Nickname,
                    Laps = car.LapsDone,
                    TotalMs = c.TotalMs,
                    GapMs = c.GapMs,
                    BestLapMs = best,
                    BestLapNumber = best is { } b ? car.LapTimes.IndexOf(b) + 1 : null,
                    PenaltySeconds = car.PenaltySeconds,
                    Warnings = car.Warnings,
                    Status = c.Status,
                    FromSeason = car.Driver.FromSeason,
                    LapTimes = [.. car.LapTimes]
                };
            }).ToList()
        };
    }

    public async Task SaveAsync(SavedRace race, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        db.Races.Add(race);
        await db.SaveChangesAsync(ct);
    }

    public async Task<SavedRace?> FindAsync(Guid id, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Races.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct);
    }

    public static string ToCsv(SavedRace race)
    {
        var csv = new StringBuilder();
        csv.AppendLine("Position,Number,Code,Driver,Team,Type,Nickname,Laps,Time,Gap,BestLap,BestLapNumber,PenaltySeconds,TrackLimitWarnings,Status");
        foreach (var e in race.Entries)
        {
            string[] cells =
            [
                e.Position.ToString(CultureInfo.InvariantCulture), e.Number.ToString(CultureInfo.InvariantCulture), e.Code, e.Name, e.Team,
                e.Kind, e.Nickname ?? "", e.Laps.ToString(CultureInfo.InvariantCulture), Clock(e.TotalMs),
                e.GapMs is { } g ? $"+{g / 1000.0:0.000}" : "", Clock(e.BestLapMs), e.BestLapNumber?.ToString(CultureInfo.InvariantCulture) ?? "",
                e.PenaltySeconds.ToString(CultureInfo.InvariantCulture), e.Warnings.ToString(CultureInfo.InvariantCulture), e.Status
            ];
            csv.AppendLine(string.Join(',', cells.Select(Escape)));
        }
        return csv.ToString();
    }

    public static string ToJson(SavedRace race) => JsonSerializer.Serialize(new
    {
        race.Id,
        race.RoomCode,
        Track = new { race.TrackSlug, race.LayoutId, race.TrackName, race.LayoutSeasons, race.LengthM },
        race.Season,
        race.RaceName,
        race.GridNote,
        race.LapCount,
        race.Preset,
        race.StartedUtc,
        race.FinishedUtc,
        Classification = race.Entries,
        KeyframeFormat = "second, then for each car: slot, x (dm), z (dm), distance since start (dm)",
        Keyframes = JsonSerializer.Deserialize<int[][]>(race.KeyframesJson)
    }, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true });

    public static string Clock(long? ms)
    {
        if (ms is not { } v) return "";
        var t = TimeSpan.FromMilliseconds(v);
        return t.TotalHours >= 1
            ? t.ToString(@"h\:mm\:ss\.fff", CultureInfo.InvariantCulture)
            : t.ToString(@"m\:ss\.fff", CultureInfo.InvariantCulture);
    }

    /// <summary>Quotes a CSV cell when needed, and defuses cells a spreadsheet would run as a formula.</summary>
    public static string Escape(string cell)
    {
        if (cell.Length > 0 && "=+-@\t\r".Contains(cell[0]) && !double.TryParse(cell, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
            cell = "'" + cell;
        return cell.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? $"\"{cell.Replace("\"", "\"\"")}\"" : cell;
    }
}
