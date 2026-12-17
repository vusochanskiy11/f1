using F1Compare.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;

namespace F1Compare.Infrastructure;

public sealed record RaceRow(Race Race, bool Downloaded);

/// <summary>Reads stored races and builds cached comparisons.</summary>
public sealed class RaceStore(IDbContextFactory<F1DbContext> contexts, CircuitCatalog catalog, HybridCache cache)
{
    public const int MaxRaces = 5;
    private const string CatalogueTag = "catalogue";

    /// <summary>Distinct seasons raced per circuit. Falls back to the bundled list until the first sync finishes.</summary>
    public async Task<IReadOnlyDictionary<string, int[]>> SeasonsByCircuitAsync(CancellationToken ct) =>
        await cache.GetOrCreateAsync("seasons-by-circuit", async token =>
        {
            await using var db = await contexts.CreateDbContextAsync(token);
            var rows = await db.Races.Select(r => new { r.CircuitSlug, r.Season }).Distinct().ToListAsync(token);
            return rows.Count > 0
                ? rows.GroupBy(r => r.CircuitSlug).ToDictionary(g => g.Key, g => g.Select(r => r.Season).Order().ToArray())
                : catalog.All.ToDictionary(c => c.Slug, c => c.Layouts.SelectMany(l => l.Seasons).Distinct().Order().ToArray());
        }, tags: [CatalogueTag], cancellationToken: ct);

    public async Task<IReadOnlyList<RaceRow>> RacesAtAsync(string slug, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        return await db.Races.Where(r => r.CircuitSlug == slug)
            .LeftJoin(db.RaceDetails, r => r.Id, d => d.RaceId, (r, d) => new { Race = r, Downloaded = d != null })
            .OrderByDescending(x => x.Race.Id)
            .Select(x => new RaceRow(x.Race, x.Downloaded))
            .AsNoTracking().ToListAsync(ct);
    }

    /// <summary>Races named by the tokens, oldest first. A bare year picks the first race of a double-header.</summary>
    public async Task<IReadOnlyList<Race>> ResolveAsync(string slug, IReadOnlyList<RaceToken> tokens, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var races = await db.Races.Where(r => r.CircuitSlug == slug).OrderBy(r => r.Id).AsNoTracking().ToListAsync(ct);
        return tokens.Select(t => races.FirstOrDefault(t.Matches)).OfType<Race>().DistinctBy(r => r.Id).OrderBy(r => r.Id).ToList();
    }

    /// <summary>Ids that still need a download before they can be compared.</summary>
    public async Task<IReadOnlyList<int>> MissingAsync(IEnumerable<int> raceIds, CancellationToken ct)
    {
        var ids = raceIds.ToList();
        await using var db = await contexts.CreateDbContextAsync(ct);
        var stored = await db.RaceDetails.Where(d => ids.Contains(d.RaceId)).Select(d => d.RaceId).ToListAsync(ct);
        return ids.Except(stored).ToList();
    }

    /// <summary>Builds the comparison. Every race must already be downloaded.</summary>
    public async Task<Comparison> CompareAsync(Circuit circuit, IReadOnlyList<Race> races, CancellationToken ct) =>
        await cache.GetOrCreateAsync($"compare-{string.Join('-', races.Select(r => r.Id))}", async token =>
        {
            await using var db = await contexts.CreateDbContextAsync(token);
            var ids = races.Select(r => r.Id).ToList();
            var details = await db.RaceDetails.AsNoTracking().Where(d => ids.Contains(d.RaceId)).ToDictionaryAsync(d => d.RaceId, token);
            var entries = (await db.RaceEntries.AsNoTracking().Where(e => ids.Contains(e.RaceId)).ToListAsync(token)).ToLookup(e => e.RaceId);
            var doubles = (await db.Races.Where(r => r.CircuitSlug == circuit.Slug).GroupBy(r => r.Season)
                .Where(g => g.Count() > 1).Select(g => g.Key).ToListAsync(token)).ToHashSet();

            return new Comparison(circuit.Slug, circuit.Name, races.Select(race =>
            {
                var isDouble = doubles.Contains(race.Season);
                return ComparisonBuilder.Build(race, RaceToken.For(race, isDouble),
                    isDouble ? $"{race.Season} R{race.Round}" : race.Season.ToString(),
                    circuit.LayoutFor(race.Season, race.Name)?.Id, details[race.Id], [.. entries[race.Id]]);
            }).ToList());
        }, tags: races.Select(r => RaceTag(r.Id)), cancellationToken: ct);

    public static string RaceTag(int raceId) => $"race-{raceId}";

    internal async Task SaveCatalogueAsync(List<Race> races, CancellationToken ct)
    {
        await using (var db = await contexts.CreateDbContextAsync(ct))
        {
            var existing = await db.Races.ToDictionaryAsync(r => r.Id, ct);
            foreach (var race in races)
            {
                if (existing.TryGetValue(race.Id, out var row)) db.Entry(row).CurrentValues.SetValues(race);
                else db.Races.Add(race);
            }
            db.SyncMarks.RemoveRange(await db.SyncMarks.Where(m => m.Name == CatalogueTag).ToListAsync(ct));
            await db.SaveChangesAsync(ct);
            db.SyncMarks.Add(new() { Name = CatalogueTag, AtUtc = DateTime.UtcNow });
            await db.SaveChangesAsync(ct);
        }
        await cache.RemoveByTagAsync(CatalogueTag, ct);
    }

    internal async Task<DateTime?> CatalogueSyncedAtAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        return (await db.SyncMarks.AsNoTracking().FirstOrDefaultAsync(m => m.Name == CatalogueTag, ct))?.AtUtc;
    }

    internal async Task SaveRaceAsync(RaceDetail detail, List<RaceEntry> entries, CancellationToken ct)
    {
        await using (var db = await contexts.CreateDbContextAsync(ct))
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await db.RaceEntries.Where(e => e.RaceId == detail.RaceId).ExecuteDeleteAsync(ct);
            await db.RaceDetails.Where(d => d.RaceId == detail.RaceId).ExecuteDeleteAsync(ct);
            db.RaceDetails.Add(detail);
            db.RaceEntries.AddRange(entries);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }
        await cache.RemoveByTagAsync(RaceTag(detail.RaceId), ct);
    }

    /// <summary>Stored races worth another download: OpenF1 failed, or results may still have been provisional.</summary>
    internal async Task<IReadOnlyList<int>> StaleAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var rows = await db.RaceDetails.Join(db.Races, d => d.RaceId, r => r.Id,
            (d, r) => new { r.Id, r.Date, d.SyncedAtUtc, d.OpenF1 }).ToListAsync(ct);
        return rows.Where(x => (x.OpenF1 == OpenF1Status.Failed && x.SyncedAtUtc < DateTime.UtcNow.AddDays(-1))
                || (x.SyncedAtUtc < x.Date.AddDays(4).ToDateTime(TimeOnly.MinValue) && DateTime.UtcNow > x.SyncedAtUtc.AddHours(12)))
            .Select(x => x.Id).ToList();
    }
}
