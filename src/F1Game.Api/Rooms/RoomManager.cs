using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using F1Game.Core.Race;
using F1Game.Core.Track;
using F1Game.Infrastructure;

namespace F1Game.Api.Rooms;

/// <summary>Live rooms, kept in memory. A restart ends them; finished races are already saved.</summary>
public sealed class RoomManager(ResultStore results, ILogger<RoomManager> log)
{
    public const int MaxRooms = 200;
    private const string CodeLetters = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    private readonly ConcurrentDictionary<string, Room> _rooms = new(StringComparer.OrdinalIgnoreCase);

    public IEnumerable<Room> All => _rooms.Values;
    public Room? Find(string code) => _rooms.GetValueOrDefault(code);
    public Room? FindByRace(Guid raceId) => _rooms.Values.FirstOrDefault(r => r.RaceId == raceId);

    public Room? Create(RoomSettings settings, TrackModel track, GridSet grid, string hostToken, string nickname)
    {
        if (_rooms.Count >= MaxRooms) return null;
        var prefix = new string(settings.TrackSlug.Where(char.IsLetter).Take(3).ToArray()).ToUpperInvariant().PadRight(3, 'X');
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var code = $"{prefix}-{RandomNumberGenerator.GetString(CodeLetters, 3)}";
            var room = new Room(code, settings, track, grid, hostToken, nickname, results, log);
            if (_rooms.TryAdd(code, room)) return room;
        }
        return null;
    }

    /// <summary>Drops rooms nobody has been connected to for a while.</summary>
    public void Sweep()
    {
        var now = DateTime.UtcNow;
        foreach (var room in _rooms.Values)
        {
            if (room.HasConnections) continue;
            var idle = now - room.LastActivityUtc;
            if (idle > TimeSpan.FromMinutes(10) || (room.Phase == Core.Protocol.RacePhase.Racing && idle > TimeSpan.FromMinutes(2)))
            {
                _rooms.TryRemove(room.Code, out _);
                log.LogInformation("Closed idle room {Code}", room.Code);
            }
        }
    }
}

/// <summary>Runs every live room at a fixed 60 Hz.</summary>
public sealed class GameLoop(RoomManager rooms, ILogger<GameLoop> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var tick = TimeSpan.FromSeconds(1.0 / RaceSimulation.TicksPerSecond);
        var clock = Stopwatch.StartNew();
        var next = clock.Elapsed;
        var lastSweep = clock.Elapsed;
        while (!ct.IsCancellationRequested)
        {
            var now = clock.Elapsed;
            // After a stall, skip ahead rather than racing through a burst of catch-up ticks.
            if (now - next > TimeSpan.FromMilliseconds(250)) next = now;
            while (now >= next)
            {
                foreach (var room in rooms.All)
                {
                    try { room.Tick(); }
                    catch (Exception e) { log.LogError(e, "Room {Code} failed a tick", room.Code); }
                }
                next += tick;
            }
            if (now - lastSweep > TimeSpan.FromSeconds(30))
            {
                rooms.Sweep();
                lastSweep = now;
            }
            var wait = next - clock.Elapsed;
            if (wait > TimeSpan.Zero) await Task.Delay(wait, ct).ContinueWith(_ => { });
        }
    }
}
