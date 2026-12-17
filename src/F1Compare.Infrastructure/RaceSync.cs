using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using F1Compare.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace F1Compare.Infrastructure;

public enum SyncState { Waiting, Running, Done, Failed }

/// <param name="Percent">0 to 100 within this race.</param>
public sealed record SyncProgress(int RaceId, string Label, SyncState State, int Percent, string Message);

/// <summary>Queue of races to download, with progress any number of listeners can follow.</summary>
public sealed class SyncQueue
{
    private readonly Channel<int> _queue = Channel.CreateUnbounded<int>();
    private readonly ConcurrentDictionary<int, SyncProgress> _active = new();
    private readonly ConcurrentDictionary<Guid, Channel<SyncProgress>> _listeners = new();

    internal IAsyncEnumerable<int> ReadAsync(CancellationToken ct) => _queue.Reader.ReadAllAsync(ct);

    internal void Enqueue(int raceId)
    {
        var waiting = new SyncProgress(raceId, LabelFor(raceId), SyncState.Waiting, 0, "Waiting");
        if (_active.TryAdd(raceId, waiting)) _queue.Writer.TryWrite(raceId);
    }

    internal void Publish(SyncProgress progress)
    {
        if (progress.State is SyncState.Done or SyncState.Failed) _active.TryRemove(progress.RaceId, out _);
        else _active[progress.RaceId] = progress;
        foreach (var listener in _listeners.Values) listener.Writer.TryWrite(progress);
    }

    internal static string LabelFor(int raceId) => (raceId / 100).ToString();

    /// <summary>Queues the races and yields progress until each is done or has failed. Leaving early does not stop the download.</summary>
    public async IAsyncEnumerable<SyncProgress> DownloadAsync(IReadOnlyCollection<int> raceIds, [EnumeratorCancellation] CancellationToken ct)
    {
        var id = Guid.NewGuid();
        var channel = Channel.CreateUnbounded<SyncProgress>();
        _listeners[id] = channel;
        try
        {
            var pending = raceIds.ToHashSet();
            foreach (var raceId in raceIds) Enqueue(raceId);
            foreach (var raceId in raceIds)
            {
                if (_active.TryGetValue(raceId, out var now)) yield return now;
            }
            while (pending.Count > 0)
            {
                var progress = await channel.Reader.ReadAsync(ct);
                if (!raceIds.Contains(progress.RaceId)) continue;
                if (progress.State is SyncState.Done or SyncState.Failed) pending.Remove(progress.RaceId);
                yield return progress;
            }
        }
        finally
        {
            _listeners.TryRemove(id, out _);
        }
    }
}

/// <summary>Downloads races one at a time, so a burst of requests cannot exceed the API limits.</summary>
public sealed class RaceSyncWorker(
    SyncQueue queue, RaceStore store, JolpicaClient jolpica, OpenF1Client openF1, ApiLimiters limiters,
    IDbContextFactory<F1DbContext> contexts, ILogger<RaceSyncWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        await foreach (var raceId in queue.ReadAsync(stopping))
        {
            var label = SyncQueue.LabelFor(raceId);
            try
            {
                await DownloadAsync(raceId, label, stopping);
                queue.Publish(new(raceId, label, SyncState.Done, 100, "Ready"));
            }
            catch (Exception ex) when (!stopping.IsCancellationRequested)
            {
                log.LogWarning(ex, "Download of race {RaceId} failed", raceId);
                var message = ex is HttpRequestException { StatusCode: System.Net.HttpStatusCode.TooManyRequests }
                    ? "The results service has hit its hourly limit. Try again later."
                    : "The results service did not respond. Try again in a minute.";
                queue.Publish(new(raceId, label, SyncState.Failed, 0, message));
            }
        }
    }

    private async Task DownloadAsync(int raceId, string label, CancellationToken ct)
    {
        var reached = 0;
        void Report(int percent, string message)
        {
            reached = percent;
            queue.Publish(new(raceId, label, SyncState.Running, percent, message));
        }
        limiters.Paused = wait => Report(reached, $"The data service asked for a {Math.Ceiling(wait.TotalSeconds)} second pause");

        Race race;
        await using (var db = await contexts.CreateDbContextAsync(ct))
        {
            race = await db.Races.AsNoTracking().SingleAsync(r => r.Id == raceId, ct);
        }

        var entries = await jolpica.GetRaceAsync(race.Season, race.Round, (what, done, total) => Report(what switch
        {
            "results" => 3,
            "laps" => 5 + 75 * done / Math.Max(total, 1),
            _ => 82
        }, $"Loading {what}"), ct);
        if (entries.Count == 0) throw new InvalidDataException($"No results returned for race {raceId}.");

        var detail = new RaceDetail { RaceId = raceId, SyncedAtUtc = DateTime.UtcNow, OpenF1 = OpenF1Status.NotCovered };
        if (race.Season >= OpenF1Client.FirstSeason)
        {
            Report(88, "Loading tyres and safety cars");
            try
            {
                detail.Neutralisations = await openF1.EnrichAsync(race, entries, ct);
                detail.OpenF1 = OpenF1Status.Loaded;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // Results and laps are still useful on their own; StaleAsync picks this race up again later.
                log.LogWarning(ex, "OpenF1 data for race {RaceId} is unavailable", raceId);
                detail.OpenF1 = OpenF1Status.Failed;
            }
        }
        await store.SaveRaceAsync(detail, entries, ct);
    }
}

/// <summary>Keeps the list of races and winners current, and re-queues incomplete downloads.</summary>
public sealed class CatalogueSyncWorker(
    JolpicaClient jolpica, RaceStore store, CircuitCatalog catalog, SyncQueue queue, ILogger<CatalogueSyncWorker> log) : BackgroundService
{
    private static readonly TimeSpan Refresh = TimeSpan.FromHours(12);

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            var wait = TimeSpan.FromHours(1);
            try
            {
                if (await store.CatalogueSyncedAtAsync(stopping) is not { } last || DateTime.UtcNow - last > Refresh)
                {
                    var races = await jolpica.GetAllWinnersAsync(catalog.SlugForJolpica, stopping);
                    await store.SaveCatalogueAsync(races, stopping);
                    log.LogInformation("Race list updated: {Count} races", races.Count);
                }
                foreach (var raceId in await store.StaleAsync(stopping)) queue.Enqueue(raceId);
            }
            catch (Exception ex) when (!stopping.IsCancellationRequested)
            {
                log.LogWarning(ex, "Race list update failed; retrying in a minute");
                wait = TimeSpan.FromMinutes(1);
            }
            await Task.Delay(wait, stopping);
        }
    }
}
