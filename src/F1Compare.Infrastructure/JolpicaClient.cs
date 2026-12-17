using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using F1Compare.Core;

namespace F1Compare.Infrastructure;

/// <summary>Reads the Ergast-compatible Jolpica API (https://github.com/jolpica/jolpica-f1).</summary>
public sealed class JolpicaClient(HttpClient http)
{
    private const int PageSize = 100;

    /// <summary>Every race run so far, with its winner.</summary>
    public async Task<List<Race>> GetAllWinnersAsync(Func<string, string?> circuitSlug, CancellationToken ct)
    {
        var races = new Dictionary<int, Race>();
        await foreach (var dto in PagesAsync("results/1/", null, ct))
        {
            // Circuits without a bundled drawing are skipped; the app has nothing to show for them.
            if (circuitSlug(dto.Circuit.CircuitId) is not { } slug || dto.Results is not [var first, ..]) continue;

            var id = Race.MakeId(Int(dto.Season), Int(dto.Round));
            var names = string.Join(" / ", dto.Results.Select(r => r.Driver.FullName));
            if (races.TryGetValue(id, out var existing))
            {
                // Shared drives (1951, 1956, 1957) list two winners, which can fall on separate pages.
                existing.WinnerName += " / " + names;
                continue;
            }
            races[id] = new Race
            {
                Id = id,
                Season = Int(dto.Season),
                Round = Int(dto.Round),
                CircuitSlug = slug,
                Name = dto.RaceName,
                Date = DateOnly.Parse(dto.Date, CultureInfo.InvariantCulture),
                WinnerName = names,
                WinnerTeam = first.Constructor.Name,
                WinnerTimeMs = Long(first.Time?.Millis)
            };
        }
        return [.. races.Values];
    }

    public async Task<List<RaceEntry>> GetRaceAsync(int season, int round, Action<string, int, int> progress, CancellationToken ct)
    {
        var entries = new List<RaceEntry>();
        progress("results", 0, 1);
        await foreach (var race in PagesAsync($"{season}/{round}/results/", null, ct))
        {
            foreach (var r in race.Results ?? [])
            {
                entries.Add(new RaceEntry
                {
                    RaceId = Race.MakeId(season, round),
                    Order = entries.Count + 1,
                    DriverId = r.Driver.DriverId,
                    DriverName = r.Driver.FullName,
                    Code = r.Driver.Code ?? ShortCode(r.Driver.FamilyName),
                    Team = r.Constructor.Name,
                    CarNumber = Int(r.Number),
                    Grid = Int(r.Grid),
                    LapsCompleted = Int(r.Laps),
                    PositionText = r.PositionText,
                    Status = r.Status,
                    TimeMs = Long(r.Time?.Millis)
                });
            }
        }

        // In the 1950s one driver could appear twice after taking over a team mate's car.
        var byDriver = entries.GroupBy(e => e.DriverId).ToDictionary(g => g.Key, g => g.First());

        // Jolpica has lap times from 1996 and pit stops from 2011.
        if (season >= 1996)
        {
            await foreach (var race in PagesAsync($"{season}/{round}/laps/", (done, total) => progress("laps", done, total), ct))
            foreach (var lap in race.Laps ?? [])
            foreach (var t in lap.Timings)
            {
                if (byDriver.TryGetValue(t.DriverId, out var e) && LapTime.Parse(t.Time) is { } ms)
                    e.Laps.Add(new() { Number = Int(lap.Number), Ms = ms, Position = Int(t.Position) });
            }
        }
        if (season >= 2011)
        {
            await foreach (var race in PagesAsync($"{season}/{round}/pitstops/", (done, total) => progress("pit stops", done, total), ct))
            foreach (var stop in race.PitStops ?? [])
            {
                if (byDriver.TryGetValue(stop.DriverId, out var e))
                    e.PitStops.Add(new() { Lap = Int(stop.Lap), DurationMs = LapTime.Parse(stop.Duration) ?? 0 });
            }
        }
        foreach (var e in entries) e.Laps.Sort((a, b) => a.Number.CompareTo(b.Number));
        return entries;
    }

    private async IAsyncEnumerable<RaceDto> PagesAsync(string route, Action<int, int>? progress,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var offset = 0;
        int total;
        do
        {
            var page = await http.GetFromJsonAsync<Response>($"{route}?limit={PageSize}&offset={offset}", ct)
                ?? throw new InvalidDataException($"Empty response from Jolpica for {route}");
            total = Int(page.MRData.Total);
            offset += PageSize;
            progress?.Invoke(Math.Min(offset, total), total);
            foreach (var race in page.MRData.RaceTable.Races) yield return race;
        } while (offset < total);
    }

    private static string ShortCode(string familyName)
    {
        var letters = string.Concat(familyName.Where(char.IsLetter));
        return letters[..Math.Min(3, letters.Length)].ToUpperInvariant();
    }

    private static int Int(string? s) => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0;
    private static long? Long(string? s) => long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;

    private sealed record Response(Data MRData);
    private sealed record Data(string Total, RaceTable RaceTable);
    private sealed record RaceTable(List<RaceDto> Races);
    private sealed record RaceDto(string Season, string Round, string RaceName, string Date, CircuitDto Circuit,
        List<ResultDto>? Results, List<LapDto>? Laps, List<PitStopDto>? PitStops);
    private sealed record CircuitDto(string CircuitId);
    private sealed record ResultDto(string? Number, string PositionText, string? Grid, string? Laps, string Status,
        DriverDto Driver, ConstructorDto Constructor, TimeDto? Time);
    private sealed record DriverDto(string DriverId, string? Code, string GivenName, string FamilyName)
    {
        [JsonIgnore] public string FullName => $"{GivenName} {FamilyName}";
    }
    private sealed record ConstructorDto(string Name);
    private sealed record TimeDto(string? Millis);
    private sealed record LapDto(string Number, List<TimingDto> Timings);
    private sealed record TimingDto(string DriverId, string Time, string? Position);
    private sealed record PitStopDto(string DriverId, string Lap, string? Duration);
}
