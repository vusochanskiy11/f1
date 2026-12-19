using System.Net;
using System.Net.Http.Json;
using F1Game.Core.Contracts;

namespace F1Game.Web;

/// <summary>Server-side calls from the pages to F1Game.Api.</summary>
public sealed class GameApi(HttpClient http)
{
    public Task<List<TrackSummary>?> TracksAsync(CancellationToken ct) => Get<List<TrackSummary>>("api/tracks", ct);
    public Task<TrackDetail?> TrackAsync(string slug, CancellationToken ct) => Get<TrackDetail>($"api/tracks/{Uri.EscapeDataString(slug)}", ct);
    public Task<RoomInfo?> RoomAsync(string code, CancellationToken ct) => Get<RoomInfo>($"api/rooms/{Uri.EscapeDataString(code)}", ct);
    public Task<RoomInfo?> RoomForRaceAsync(Guid raceId, CancellationToken ct) => Get<RoomInfo>($"api/races/{raceId}/room", ct);
    public Task<RaceResultInfo?> RaceAsync(Guid raceId, CancellationToken ct) => Get<RaceResultInfo>($"api/races/{raceId}", ct);

    private async Task<T?> Get<T>(string path, CancellationToken ct) where T : class
    {
        using var response = await http.GetAsync(path, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(ct);
    }
}

/// <summary>Where the browser reaches the API: empty when nginx serves both on one origin.</summary>
public sealed record PublicApi(string BaseUrl);
