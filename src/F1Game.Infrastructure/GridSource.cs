using System.Globalization;
using System.Net.Http.Json;
using F1Compare.Infrastructure;
using F1Game.Core.Race;
using Microsoft.Extensions.Caching.Hybrid;

namespace F1Game.Infrastructure;

/// <summary>Builds the 20-car grid from a real race at the chosen circuit and season (Jolpica).</summary>
public sealed class GridSource(HttpClient http, HybridCache cache, CircuitCatalog catalog)
{
    public async Task<GridSet?> GetAsync(string slug, string layoutId, int season, CancellationToken ct)
    {
        if (catalog.Find(slug) is not { } circuit || circuit.Layouts.FirstOrDefault(l => l.Id == layoutId) is not { } layout) return null;
        var circuitId = CircuitCatalog.JolpicaIdForSlug(slug);

        // The chosen season first, then this layout's other seasons, nearest first.
        var candidates = layout.Seasons.Append(season).Distinct()
            .OrderBy(y => Math.Abs(y - season)).ThenByDescending(y => y).Take(12).ToList();

        RaceResults? main = null;
        var mainSeason = season;
        var fillers = new List<(int, IReadOnlyList<RealEntry>)>();
        foreach (var year in candidates)
        {
            var races = await ResultsAsync(year, circuitId, ct);
            if (races.Count == 0) continue;
            var race = races.FirstOrDefault(r => circuit.LayoutFor(year, r.Name)?.Id == layoutId) ?? races[0];
            if (main is null)
            {
                main = race;
                mainSeason = year;
                continue;
            }
            fillers.Add((year, race.Entries));
            if (main.Entries.Count + fillers.Sum(f => f.Item2.Count) >= GridBuilder.Size * 2) break;
        }
        if (main is null) return null;

        var drivers = GridBuilder.Build(mainSeason, main.Entries, fillers);
        var notes = new List<string>();
        if (mainSeason != season) notes.Add($"No race here in {season}; the grid is from {mainSeason}.");
        var borrowed = drivers.Where(d => d.FromSeason is not null).Select(d => d.FromSeason!.Value).Distinct().Order().ToList();
        if (borrowed.Count > 0) notes.Add($"{main.Entries.Count} cars started in {mainSeason}; the rest of the grid comes from {string.Join(", ", borrowed)}.");
        return new GridSet(mainSeason, main.Name, drivers, notes.Count == 0 ? null : string.Join(" ", notes));
    }

    private Task<List<RaceResults>> ResultsAsync(int season, string circuitId, CancellationToken ct)
    {
        var past = season < DateTime.UtcNow.Year;
        return cache.GetOrCreateAsync($"jolpica:results:{season}:{circuitId}", async token =>
        {
            var response = await http.GetFromJsonAsync<Response>($"{season}/circuits/{circuitId}/results/?limit=100", token)
                ?? throw new InvalidDataException("Empty response from Jolpica.");
            return response.MRData.RaceTable.Races.Select(r => new RaceResults(r.RaceName, Int(r.Round),
                (r.Results ?? []).Select((x, i) => new RealEntry(
                    x.Driver.DriverId,
                    x.Driver.Code ?? ShortCode(x.Driver.FamilyName),
                    $"{x.Driver.GivenName} {x.Driver.FamilyName}",
                    x.Constructor.Name,
                    GridBuilder.TeamColor(x.Constructor.ConstructorId),
                    Int(x.Number),
                    Int(x.Grid),
                    i + 1)).ToList())).ToList();
        }, new HybridCacheEntryOptions
        {
            Expiration = past ? TimeSpan.FromDays(7) : TimeSpan.FromHours(1),
            LocalCacheExpiration = past ? TimeSpan.FromDays(7) : TimeSpan.FromHours(1)
        }, cancellationToken: ct).AsTask();
    }

    private static string ShortCode(string familyName)
    {
        var letters = string.Concat(familyName.Where(char.IsLetter));
        return letters[..Math.Min(3, letters.Length)].ToUpperInvariant();
    }

    private static int Int(string? s) => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0;

    public sealed record RaceResults(string Name, int Round, List<RealEntry> Entries);

    private sealed record Response(Data MRData);
    private sealed record Data(RaceTable RaceTable);
    private sealed record RaceTable(List<RaceDto> Races);
    private sealed record RaceDto(string Round, string RaceName, List<ResultDto>? Results);
    private sealed record ResultDto(string? Number, string? Grid, DriverDto Driver, ConstructorDto Constructor);
    private sealed record DriverDto(string DriverId, string? Code, string GivenName, string FamilyName);
    private sealed record ConstructorDto(string ConstructorId, string Name);
}
