using System.Text;
using F1Compare.Core;
using F1Compare.Infrastructure;
using F1Game.Api.Rooms;
using F1Game.Core.Contracts;
using F1Game.Core.Physics;
using F1Game.Core.Track;
using F1Game.Infrastructure;
using Microsoft.AspNetCore.Http.HttpResults;

namespace F1Game.Api;

public static class Endpoints
{
    public static void MapGameApi(this WebApplication app)
    {
        var api = app.MapGroup("/api");

        api.MapGet("/tracks", (CircuitCatalog catalog) => catalog.All.Select(c =>
        {
            var seasons = c.Layouts.SelectMany(l => l.Seasons).Distinct().Order().ToList();
            return new TrackSummary(c.Slug, c.Name, c.Country, catalog.Thumbnail(c), c.Layouts.Count, seasons.Count, seasons.FirstOrDefault(), seasons.LastOrDefault());
        }).ToList()).WithSummary("Every circuit with its newest layout as a small path.");

        api.MapGet("/tracks/{slug}", Results<Ok<TrackDetail>, NotFound> (string slug, CircuitCatalog catalog) =>
        {
            if (catalog.Find(slug) is not { } c) return TypedResults.NotFound();
            var aligned = catalog.AlignedLayouts(c);
            return TypedResults.Ok(new TrackDetail(c.Slug, c.Name, c.Country, c.LengthMetres, c.AltitudeMetres,
                c.Layouts.Select(l => new LayoutInfo(l.Id, l.Index, l.SeasonsText, l.Seasons, LayoutPath(aligned[l.Id]))).ToList()));
        }).WithSummary("A circuit's layouts, drawn in one frame, with the seasons each was raced.");

        api.MapGet("/tracks/{slug}/layouts/{layoutId}/mesh", Results<Ok<TrackMeshSpec>, NotFound> (string slug, string layoutId, TrackLibrary tracks, HttpContext http) =>
        {
            if (tracks.Find(slug, layoutId) is not { } track) return TypedResults.NotFound();
            http.Response.Headers.ETag = $"\"{track.Spec.Hash}\"";
            http.Response.Headers.CacheControl = "public, max-age=86400";
            return TypedResults.Ok(track.Spec);
        }).WithSummary("The generated 3D map: centreline, barriers, kerbs, grid slots and scenery.");

        api.MapGet("/tracks/{slug}/layouts/{layoutId}/grid", async Task<Results<Ok<GridPreview>, NotFound>> (string slug, string layoutId, int season, GridSource grids, CancellationToken ct) =>
        {
            if (await grids.GetAsync(slug, layoutId, season, ct) is not { } grid) return TypedResults.NotFound();
            return TypedResults.Ok(new GridPreview(grid.Season, grid.RaceName, grid.Note,
                grid.Drivers.Select((d, i) => new GridDriverInfo(i, d.Code, d.Name, d.Team, d.TeamColor, d.Number, d.FromSeason)).ToList()));
        }).WithSummary("The 20-car grid a lobby would get for this season, from Jolpica.");

        api.MapPost("/rooms", async Task<Results<Created<CreateRoomResponse>, ValidationProblem, NotFound<string>, ProblemHttpResult>> (
            CreateRoomRequest request, TrackLibrary tracks, GridSource grids, RoomManager rooms, CancellationToken ct) =>
        {
            if (tracks.Catalog.Find(request.TrackSlug) is not { } circuit || circuit.Layouts.FirstOrDefault(l => l.Id == request.LayoutId) is not { } layout)
                return TypedResults.NotFound("Unknown track or layout.");
            if (!layout.Seasons.Contains(request.SeasonYear))
                return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["seasonYear"] = [$"This layout was raced in {layout.SeasonsText}."] });
            if (Room.CleanNickname(request.Nickname) is not { } nickname)
                return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["nickname"] = ["Enter a nickname."] });

            var track = tracks.Find(request.TrackSlug, request.LayoutId)!;
            var grid = await grids.GetAsync(request.TrackSlug, request.LayoutId, request.SeasonYear, ct);
            if (grid is null || grid.Drivers.Count == 0)
                return TypedResults.Problem("Jolpica has no results for this circuit yet.", statusCode: StatusCodes.Status502BadGateway);

            var settings = new RoomSettings(request.TrackSlug, request.LayoutId, request.SeasonYear, request.LapCount, request.MaxHumans,
                request.AllowBots, Enum.Parse<PhysicsPreset>(request.PhysicsPreset));
            var room = rooms.Create(settings, track, grid, request.HostToken, nickname);
            if (room is null) return TypedResults.Problem("The server has too many rooms open. Try again in a few minutes.", statusCode: StatusCodes.Status503ServiceUnavailable);
            return TypedResults.Created($"/api/rooms/{room.Code}", new CreateRoomResponse(room.Code, $"/lobby/{room.Code}"));
        }).WithSummary("Opens a lobby. The host's browser keeps HostToken in localStorage.");

        api.MapGet("/rooms/{code}", Results<Ok<RoomInfo>, NotFound> (string code, RoomManager rooms, CircuitCatalog catalog) =>
            rooms.Find(code) is { } room ? TypedResults.Ok(room.Info(PathFor(catalog, room))) : TypedResults.NotFound());

        api.MapGet("/races/{raceId:guid}/room", Results<Ok<RoomInfo>, NotFound> (Guid raceId, RoomManager rooms, CircuitCatalog catalog) =>
            rooms.FindByRace(raceId) is { } room ? TypedResults.Ok(room.Info(PathFor(catalog, room))) : TypedResults.NotFound())
            .WithSummary("The live room running a race, if it is still open.");

        api.MapGet("/races/{raceId:guid}", async Task<Results<Ok<RaceResultInfo>, NotFound>> (Guid raceId, ResultStore store, CircuitCatalog catalog, CancellationToken ct) =>
        {
            if (await store.FindAsync(raceId, ct) is not { } race) return TypedResults.NotFound();
            var path = catalog.Find(race.TrackSlug) is { } c && catalog.AlignedLayouts(c).TryGetValue(race.LayoutId, out var a) ? LayoutPath(a) : "";
            return TypedResults.Ok(new RaceResultInfo(race.Id, race.RoomCode, race.TrackSlug, race.TrackName, race.LayoutId, race.LayoutSeasons, path,
                race.Season, race.RaceName, race.GridNote, race.LapCount, race.Preset, race.LengthM, race.FinishedUtc,
                race.Entries.Select(e => new ResultEntry(e.Position, e.Slot, e.Code, e.Name, e.Team, e.TeamColor, e.Number, e.Kind, e.Nickname,
                    e.Laps, e.TotalMs, e.GapMs, e.BestLapMs, e.BestLapNumber, e.PenaltySeconds, e.Warnings, e.Status, e.FromSeason)).ToList()));
        }).WithSummary("A finished race's classification.");

        api.MapGet("/races/{raceId:guid}/export", async Task<Results<FileContentHttpResult, NotFound, BadRequest<string>>> (Guid raceId, string? format, ResultStore store, CancellationToken ct) =>
        {
            if (await store.FindAsync(raceId, ct) is not { } race) return TypedResults.NotFound();
            var name = $"{race.TrackSlug}-{race.FinishedUtc:yyyyMMdd-HHmm}";
            return (format ?? "csv").ToLowerInvariant() switch
            {
                "csv" => TypedResults.File(Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(ResultStore.ToCsv(race))).ToArray(), "text/csv; charset=utf-8", $"{name}.csv"),
                "json" => TypedResults.File(Encoding.UTF8.GetBytes(ResultStore.ToJson(race)), "application/json", $"{name}.json"),
                _ => TypedResults.BadRequest("format must be csv or json; the PNG card is drawn in the browser.")
            };
        }).WithSummary("Classification as CSV, or the full report with lap times and position keyframes as JSON.");

        app.MapGet("/health", () => TypedResults.Ok(new { status = "ok" })).ExcludeFromDescription();
    }

    private static string PathFor(CircuitCatalog catalog, Room room) =>
        catalog.Find(room.Settings.TrackSlug) is { } c && catalog.AlignedLayouts(c).TryGetValue(room.Settings.LayoutId, out var a) ? LayoutPath(a) : "";

    private static string LayoutPath(AlignedLayout layout) => LayoutGeometry.ToPath(layout.Points) + "Z";
}

public sealed record GridPreview(int Season, string RaceName, string? Note, IReadOnlyList<GridDriverInfo> Drivers);
