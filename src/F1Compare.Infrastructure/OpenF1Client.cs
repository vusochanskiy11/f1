using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using F1Compare.Core;
using Microsoft.Extensions.Caching.Hybrid;

namespace F1Compare.Infrastructure;

/// <summary>Reads tyre stints, safety-car messages and sector times from OpenF1 (https://openf1.org), 2023 onward.</summary>
public sealed class OpenF1Client(HttpClient http, HybridCache cache)
{
    public const int FirstSeason = 2023;

    /// <summary>Adds OpenF1 data to the entries and returns the neutralised laps.</summary>
    public async Task<List<Neutralisation>> EnrichAsync(Race race, IReadOnlyList<RaceEntry> entries, CancellationToken ct)
    {
        var session = await FindSessionAsync(race, ct)
            ?? throw new InvalidDataException($"OpenF1 has no session for {race.Season} {race.Name}.");

        var stints = await GetAsync<StintDto>($"stints?session_key={session}", ct);
        var laps = await GetAsync<LapDto>($"laps?session_key={session}", ct);
        var messages = await GetAsync<MessageDto>($"race_control?session_key={session}", ct);

        foreach (var entry in entries)
        {
            entry.Stints = stints
                .Where(s => s.DriverNumber == entry.CarNumber && s is { LapStart: not null, LapEnd: not null } && s.LapEnd >= s.LapStart)
                .OrderBy(s => s.LapStart)
                .Select(s => new TyreStint
                {
                    StartLap = s.LapStart!.Value,
                    EndLap = s.LapEnd!.Value,
                    Compound = s.Compound ?? "UNKNOWN",
                    AgeAtStart = s.TyreAge ?? 0
                }).ToList();

            var sectors = laps.Where(l => l.DriverNumber == entry.CarNumber).GroupBy(l => l.LapNumber).ToDictionary(g => g.Key, g => g.First());
            foreach (var lap in entry.Laps)
            {
                if (!sectors.TryGetValue(lap.Number, out var s)) continue;
                lap.Sector1Ms = Ms(s.Sector1);
                lap.Sector2Ms = Ms(s.Sector2);
                lap.Sector3Ms = Ms(s.Sector3);
            }
        }
        return ParseNeutralisations(messages.Select(m => (m.Lap ?? 1, m.Message ?? "")), entries.Max(e => e.LapsCompleted));
    }

    /// <summary>Turns race-control messages, in time order, into lap ranges.</summary>
    public static List<Neutralisation> ParseNeutralisations(IEnumerable<(int Lap, string Message)> messages, int raceLaps)
    {
        var result = new List<Neutralisation>();
        Neutralisation? open = null;

        void Close(int lap)
        {
            if (open is null) return;
            open.EndLap = Math.Clamp(lap, open.StartLap, raceLaps);
            open = null;
        }
        void Open(NeutralisationKind kind, int lap)
        {
            Close(lap);
            if (lap > raceLaps) return;
            result.Add(open = new() { Kind = kind, StartLap = lap, EndLap = raceLaps });
        }

        foreach (var (lap, message) in messages)
        {
            if (message.StartsWith("CHEQUERED FLAG", StringComparison.Ordinal)) break;
            if (message.StartsWith("VIRTUAL SAFETY CAR DEPLOYED", StringComparison.Ordinal)) Open(NeutralisationKind.VirtualSafetyCar, lap);
            else if (message.StartsWith("SAFETY CAR DEPLOYED", StringComparison.Ordinal)) Open(NeutralisationKind.SafetyCar, lap);
            else if (message.StartsWith("RED FLAG", StringComparison.Ordinal)) Open(NeutralisationKind.RedFlag, lap);
            else if (message.StartsWith("VIRTUAL SAFETY CAR ENDING", StringComparison.Ordinal)
                || message.StartsWith("SAFETY CAR IN THIS LAP", StringComparison.Ordinal)
                || message.StartsWith("STANDING START", StringComparison.Ordinal)
                || message.StartsWith("SAFETY CAR WILL ENTER PITS", StringComparison.Ordinal)) Close(lap);
        }
        return result;
    }

    private async Task<int?> FindSessionAsync(Race race, CancellationToken ct)
    {
        var sessions = await cache.GetOrCreateAsync($"openf1-sessions-{race.Season}",
            async token => await GetAsync<SessionDto>($"sessions?year={race.Season}&session_name=Race", token),
            new() { Expiration = TimeSpan.FromHours(6) }, cancellationToken: ct);

        // Night races in the Americas start on the next UTC day, so allow a day either way.
        var noon = race.Date.ToDateTime(new TimeOnly(12, 0), DateTimeKind.Utc);
        return sessions.Where(s => !s.IsCancelled)
            .Select(s => (s.SessionKey, Away: (s.DateStart.UtcDateTime - noon).Duration()))
            .Where(s => s.Away < TimeSpan.FromDays(1.5))
            .OrderBy(s => s.Away)
            .Select(s => (int?)s.SessionKey).FirstOrDefault();
    }

    private async Task<List<T>> GetAsync<T>(string route, CancellationToken ct)
    {
        using var response = await http.GetAsync(route, ct);
        // OpenF1 answers 404 for an empty result.
        if (response.StatusCode == HttpStatusCode.NotFound) return [];
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<List<T>>(ct) ?? [];
    }

    private static int? Ms(double? seconds) => seconds is { } s ? (int)Math.Round(s * 1000) : null;

    private sealed record SessionDto(
        [property: JsonPropertyName("session_key")] int SessionKey,
        [property: JsonPropertyName("date_start")] DateTimeOffset DateStart,
        [property: JsonPropertyName("is_cancelled")] bool IsCancelled);

    private sealed record StintDto(
        [property: JsonPropertyName("driver_number")] int DriverNumber,
        [property: JsonPropertyName("lap_start")] int? LapStart,
        [property: JsonPropertyName("lap_end")] int? LapEnd,
        [property: JsonPropertyName("compound")] string? Compound,
        [property: JsonPropertyName("tyre_age_at_start")] int? TyreAge);

    private sealed record LapDto(
        [property: JsonPropertyName("driver_number")] int DriverNumber,
        [property: JsonPropertyName("lap_number")] int LapNumber,
        [property: JsonPropertyName("duration_sector_1")] double? Sector1,
        [property: JsonPropertyName("duration_sector_2")] double? Sector2,
        [property: JsonPropertyName("duration_sector_3")] double? Sector3);

    private sealed record MessageDto(
        [property: JsonPropertyName("lap_number")] int? Lap,
        [property: JsonPropertyName("message")] string? Message);
}
