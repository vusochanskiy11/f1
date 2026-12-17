using System.ComponentModel.DataAnnotations;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using F1Compare.Core;
using F1Compare.Infrastructure;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace F1Compare.Web;

public static class Api
{
    public static void MapF1Api(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api").WithTags("F1 Compare");
        api.MapGet("/tracks", GetTracks).WithSummary("All circuits with the seasons raced at each");
        api.MapGet("/tracks/{slug}/races", GetRaces).WithSummary("Every race held at a circuit");
        api.MapGet("/compare", Compare).WithSummary("Compare downloaded races; 409 lists the ones still to download");
        api.MapGet("/sync", Sync).WithSummary("Download the races, streaming progress as server-sent events");
    }

    private static async Task<Ok<IEnumerable<TrackSummary>>> GetTracks(CircuitCatalog catalog, RaceStore store, CancellationToken ct)
    {
        var seasons = await store.SeasonsByCircuitAsync(ct);
        return TypedResults.Ok(catalog.All.Select(c => new TrackSummary(
            c.Slug, c.Name, c.Country, c.Layouts.Count, c.LengthMetres, seasons.GetValueOrDefault(c.Slug, []))));
    }

    private static async Task<Results<Ok<IReadOnlyList<RaceRow>>, NotFound>> GetRaces(
        string slug, CircuitCatalog catalog, RaceStore store, CancellationToken ct) =>
        catalog.Find(slug) is null ? TypedResults.NotFound() : TypedResults.Ok(await store.RacesAtAsync(slug, ct));

    private static async Task<Results<Ok<Comparison>, NotFound, Conflict<MissingRaces>>> Compare(
        [AsParameters] RaceQuery query, CircuitCatalog catalog, RaceStore store, CancellationToken ct)
    {
        if (catalog.Find(query.Track) is not { } circuit) return TypedResults.NotFound();
        var races = await store.ResolveAsync(circuit.Slug, query.Tokens(), ct);
        if (races.Count == 0) return TypedResults.NotFound();
        var missing = await store.MissingAsync(races.Select(r => r.Id), ct);
        if (missing.Count > 0) return TypedResults.Conflict(new MissingRaces(missing));
        return TypedResults.Ok(await store.CompareAsync(circuit, races, ct));
    }

    private static async Task<Results<ServerSentEventsResult<SyncProgress?>, NotFound>> Sync(
        [AsParameters] RaceQuery query, HttpResponse response, CircuitCatalog catalog, RaceStore store, SyncQueue queue, CancellationToken ct)
    {
        if (catalog.Find(query.Track) is not { } circuit) return TypedResults.NotFound();
        var races = await store.ResolveAsync(circuit.Slug, query.Tokens(), ct);
        var missing = await store.MissingAsync(races.Select(r => r.Id), ct);
        response.Headers["X-Accel-Buffering"] = "no";
        return TypedResults.ServerSentEvents(Events(ct));

        async IAsyncEnumerable<SseItem<SyncProgress?>> Events([EnumeratorCancellation] CancellationToken token)
        {
            await foreach (var progress in queue.DownloadAsync(missing, token)) yield return new(progress, "progress");
            yield return new(null, "complete");
        }
    }
}

public sealed record TrackSummary(string Slug, string Name, string Country, int Layouts, int? LengthMetres, int[] Seasons);

public sealed record MissingRaces(IReadOnlyList<int> RaceIds);

public sealed class RaceQuery : IValidatableObject
{
    [FromQuery, Required, StringLength(60)]
    public string Track { get; set; } = "";

    /// <summary>Comma-separated seasons, such as "2023,2024". Use "2020.5" to name a round.</summary>
    [FromQuery, Required, StringLength(100)]
    public string Years { get; set; } = "";

    public IReadOnlyList<RaceToken> Tokens() => RaceToken.TryParseList([Years], out var tokens) ? tokens : [];

    public IEnumerable<ValidationResult> Validate(ValidationContext context)
    {
        if (!RaceToken.TryParseList([Years], out var tokens) || tokens.Count is 0 or > RaceStore.MaxRaces)
            yield return new($"Give 1 to {RaceStore.MaxRaces} seasons, such as 2023,2024.", [nameof(Years)]);
    }
}
