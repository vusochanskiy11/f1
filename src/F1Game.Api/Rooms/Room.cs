using System.Text.Json;
using System.Text.Json.Nodes;
using F1Game.Core.Contracts;
using F1Game.Core.Physics;
using F1Game.Core.Protocol;
using F1Game.Core.Race;
using F1Game.Core.Track;
using F1Game.Infrastructure;

namespace F1Game.Api.Rooms;

public sealed record RoomSettings(string TrackSlug, string LayoutId, int Season, int LapCount, int MaxHumans, bool AllowBots, PhysicsPreset Preset);

public sealed class Player(string token, string nickname)
{
    public string Token { get; } = token;
    public string Nickname { get; set; } = nickname;
    public int? Slot { get; set; }
    public bool Ready { get; set; }
    public bool Loaded { get; set; }
    public bool InRace { get; set; }
    public Connection? Connection { get; set; }
    public bool Connected => Connection is { Open: true };
}

/// <summary>
/// A lobby and its races. Every change happens under one lock; the game loop calls
/// <see cref="Tick"/> 60 times a second and sockets call the On* methods.
/// </summary>
public sealed class Room
{
    private const int CountdownTicks = 4 * RaceSimulation.TicksPerSecond;
    private const int LoadingLimitTicks = 20 * RaceSimulation.TicksPerSecond;
    private const int FullEvery = 30;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly object _gate = new();
    private readonly Dictionary<string, Player> _players = [];
    private readonly List<Connection> _spectators = [];
    private readonly ResultStore _results;
    private readonly ILogger _log;
    private readonly Dictionary<int, CarStateDto> _lastSent = [];
    private int _broadcasts;
    private uint _loadingStart;
    private DateTime _startedUtc;
    private RaceSimulation? _sim;

    public string Code { get; }
    public RoomSettings Settings { get; private set; }
    public TrackModel Track { get; }
    public GridSet Grid { get; }
    public RacePhase Phase { get; private set; } = RacePhase.Lobby;
    public Guid RaceId { get; private set; } = Guid.NewGuid();
    public ushort Generation { get; private set; } = 1;
    public string HostToken { get; private set; }
    public DateTime LastActivityUtc { get; private set; } = DateTime.UtcNow;

    public Room(string code, RoomSettings settings, TrackModel track, GridSet grid, string hostToken, string hostNickname, ResultStore results, ILogger log)
    {
        Code = code;
        Settings = settings;
        Track = track;
        Grid = grid;
        HostToken = hostToken;
        _results = results;
        _log = log;
        _players[hostToken] = new Player(hostToken, hostNickname) { Slot = 0 };
    }

    public bool HasConnections
    {
        get { lock (_gate) return _players.Values.Any(p => p.Connected) || _spectators.Any(s => s.Open); }
    }

    public RoomInfo Info(string layoutPath)
    {
        lock (_gate)
        {
            return new RoomInfo(Code, Phase.ToString(), RaceId, Settings.TrackSlug, Track.Spec.Name, Settings.LayoutId, Track.Spec.Seasons,
                layoutPath, Grid.Season, Grid.RaceName, Grid.Note, Settings.LapCount, Settings.MaxHumans, Settings.AllowBots,
                Settings.Preset.ToString(), Track.Spec.Hash, Track.Length,
                Grid.Drivers.Select((d, i) => new GridDriverInfo(i, d.Code, d.Name, d.Team, d.TeamColor, d.Number, d.FromSeason)).ToList());
        }
    }

    // ---- Connections ------------------------------------------------------------------------

    public void Join(Connection conn, string nickname)
    {
        lock (_gate)
        {
            LastActivityUtc = DateTime.UtcNow;
            if (!_players.TryGetValue(conn.Token, out var player))
            {
                var humans = _players.Values.Count(p => p.Slot is not null);
                var free = FreeSlot();
                if (Phase == RacePhase.Lobby && humans < Settings.MaxHumans && free is not null)
                    _players[conn.Token] = player = new Player(conn.Token, nickname) { Slot = free };
            }
            if (player is null)
            {
                _spectators.Add(conn);
                Welcome(conn, null);
                return;
            }

            player.Connection?.Close("Opened in another tab");
            player.Connection = conn;
            if (Phase == RacePhase.Lobby && !string.IsNullOrWhiteSpace(nickname)) player.Nickname = nickname;
            player.InRace = false;
            Welcome(conn, player);
            BroadcastRoster();
        }
    }

    public void Leave(Connection conn)
    {
        lock (_gate)
        {
            LastActivityUtc = DateTime.UtcNow;
            _spectators.Remove(conn);
            var player = _players.Values.FirstOrDefault(p => ReferenceEquals(p.Connection, conn));
            if (player is null) return;
            player.Connection = null;
            player.InRace = false;
            if (Phase == RacePhase.Lobby)
            {
                // Leaving the lobby gives the car back to a bot; a new host is picked if needed.
                _players.Remove(player.Token);
                if (player.Token == HostToken && _players.Values.FirstOrDefault(p => p.Slot is not null) is { } next) HostToken = next.Token;
            }
            else if (_sim?.Cars.FirstOrDefault(c => c.PlayerToken == player.Token) is { } car && !car.Finished)
            {
                car.StandIn = true;
                car.DisconnectedAtTick ??= _sim.Tick;
            }
            BroadcastRoster();
        }
    }

    public void OnInput(Connection conn, ReadOnlyMemory<byte> data)
    {
        if (!ClientInputDto.TryRead(data.Span, out var input)) return;
        var sim = _sim;
        var car = sim?.Cars.FirstOrDefault(c => c.PlayerToken == conn.Token);
        if (car is null || car.Inputs.Count > 30) return;
        car.Inputs.Enqueue(input);
    }

    public void OnText(Connection conn, string text)
    {
        JsonObject? message;
        try { message = JsonNode.Parse(text) as JsonObject; }
        catch (JsonException) { return; }
        if (message?["t"]?.GetValue<string>() is not { } type) return;

        lock (_gate)
        {
            LastActivityUtc = DateTime.UtcNow;
            if (type == "pong")
            {
                conn.PingMs = (int)Math.Min(9999, Environment.TickCount64 - conn.PingSentAt);
                return;
            }
            if (!_players.TryGetValue(conn.Token, out var player) || !ReferenceEquals(player.Connection, conn)) return;
            var host = player.Token == HostToken;
            switch (type)
            {
                case "nick" when Phase == RacePhase.Lobby:
                    player.Nickname = CleanNickname(Str(message, "name")) ?? player.Nickname;
                    break;
                case "take" when Phase == RacePhase.Lobby:
                    var slot = Int(message, "slot");
                    if (slot >= 0 && slot < Grid.Drivers.Count && _players.Values.All(p => p.Slot != slot))
                    {
                        player.Slot = slot;
                        player.Ready = false;
                        // Tell the browser its new seat; the roster alone does not say which one is yours.
                        Welcome(conn, player);
                    }
                    break;
                case "loaded":
                    player.Loaded = Str(message, "hash") == Track.Spec.Hash;
                    break;
                case "ready" when Phase == RacePhase.Lobby:
                    player.Ready = player.Loaded && Bool(message, "ready");
                    break;
                case "settings" when Phase == RacePhase.Lobby && host:
                    var laps = Math.Clamp(Int(message, "laps", Settings.LapCount), 1, 60);
                    var maxHumans = Math.Clamp(Int(message, "maxHumans", Settings.MaxHumans), Math.Max(1, _players.Values.Count(p => p.Slot is not null)), 20);
                    var preset = Enum.TryParse<PhysicsPreset>(Str(message, "preset"), out var pp) ? pp : Settings.Preset;
                    Settings = Settings with { LapCount = laps, MaxHumans = maxHumans, AllowBots = Bool(message, "allowBots", Settings.AllowBots), Preset = preset };
                    foreach (var p in _players.Values) p.Ready = false;
                    break;
                case "start" when Phase == RacePhase.Lobby && host:
                    StartRace();
                    break;
                case "joinRace" when Phase is RacePhase.Loading or RacePhase.Countdown or RacePhase.Racing:
                    if (Str(message, "raceId") != RaceId.ToString() || Str(message, "hash") != Track.Spec.Hash) break;
                    player.InRace = true;
                    if (_sim?.Cars.FirstOrDefault(c => c.PlayerToken == player.Token) is { Finished: false, Retired: false } car)
                    {
                        car.StandIn = false;
                        car.DisconnectedAtTick = null;
                        car.Inputs.Clear();
                    }
                    conn.NeedsFullSnapshot = true;
                    break;
                case "leave" when Phase is RacePhase.Loading or RacePhase.Countdown or RacePhase.Racing:
                    player.InRace = false;
                    if (_sim?.Cars.FirstOrDefault(c => c.PlayerToken == player.Token) is { } quitting) _sim.Withdraw(quitting);
                    break;
                case "rematch" when Phase == RacePhase.Finished && host:
                    Rematch();
                    return;
                default:
                    return;
            }
            BroadcastRoster();
        }
    }

    // ---- Race lifecycle ---------------------------------------------------------------------

    private void StartRace()
    {
        var humans = _players.Values.Where(p => p.Slot is not null).ToDictionary(p => p.Slot!.Value);
        var slots = Grid.Drivers.Select((d, i) => (Slot: i, Driver: d, Human: humans.GetValueOrDefault(i)))
            .Where(s => Settings.AllowBots || s.Human is not null)
            .Select(s => (s.Slot, s.Driver, s.Human?.Token, s.Human?.Nickname))
            .ToList();
        _sim = new RaceSimulation(Track, Settings.Preset, Settings.LapCount, slots);
        foreach (var car in _sim.Cars.Where(c => c.PlayerToken is not null))
            if (!_players[car.PlayerToken!].Connected) car.DisconnectedAtTick = 0;
        _lastSent.Clear();
        _broadcasts = 0;
        _loadingStart = 0;
        Phase = RacePhase.Loading;
        _startedUtc = DateTime.UtcNow;
        Broadcast(PhaseMessage());
    }

    private void Rematch()
    {
        _sim = null;
        Phase = RacePhase.Lobby;
        RaceId = Guid.NewGuid();
        Generation++;
        foreach (var p in _players.Values) { p.Ready = false; p.InRace = false; }
        // People who left during the race give their car back.
        foreach (var gone in _players.Values.Where(p => !p.Connected).ToList()) _players.Remove(gone.Token);
        if (!_players.ContainsKey(HostToken) && _players.Values.FirstOrDefault() is { } next) HostToken = next.Token;
        Broadcast(PhaseMessage());
        BroadcastRoster();
    }

    public void Tick()
    {
        lock (_gate)
        {
            if (_sim is not { } sim || Phase is RacePhase.Lobby or RacePhase.Finished) return;
            var before = sim.Phase;
            sim.Step();

            if (Phase == RacePhase.Loading)
            {
                var waiting = _players.Values.Any(p => p.Slot is not null && p.Connected && !p.InRace);
                if (!waiting || sim.Tick - _loadingStart > LoadingLimitTicks)
                {
                    foreach (var car in sim.Cars.Where(c => c.PlayerToken is not null && !_players[c.PlayerToken].InRace))
                        car.DisconnectedAtTick ??= sim.Tick;
                    sim.BeginCountdown(CountdownTicks);
                    Phase = RacePhase.Countdown;
                    Broadcast(PhaseMessage());
                }
            }
            if (sim.Phase != before)
            {
                Phase = sim.Phase;
                if (Phase == RacePhase.Racing) Broadcast(PhaseMessage());
            }

            foreach (var lap in sim.DrainLapEvents()) Broadcast(JsonSerializer.Serialize(new { t = "lap", lap.Slot, lap.Lap, lap.LapMs, lap.GapToLeaderMs, pb = lap.IsPersonalBest, lap.Tick }, Json));

            foreach (var car in sim.Cars)
                car.LagGhost = car.PlayerToken is { } token && _players.TryGetValue(token, out var p) && p.Connection is { PingMs: > 300 };

            var every = Phase == RacePhase.Loading ? 10 : 2;
            if (sim.Tick % every == 0) BroadcastSnapshot(sim);
            if (sim.Tick % 120 == 0)
            {
                Ping();
                BroadcastRoster();
            }

            if (Phase == RacePhase.Finished) Finish(sim);
        }
    }

    private void Finish(RaceSimulation sim)
    {
        BroadcastSnapshot(sim);
        var saved = ResultStore.FromSimulation(RaceId, Code, sim, Grid, _startedUtc);
        var raceId = RaceId;
        _ = Task.Run(async () =>
        {
            try { await _results.SaveAsync(saved, CancellationToken.None); }
            catch (Exception e) { _log.LogError(e, "Could not save race {RaceId}", raceId); }
            finally { lock (_gate) Broadcast(JsonSerializer.Serialize(new { t = "finish", raceId, results = $"/results/{raceId}" }, Json)); }
        });
    }

    // ---- Messages ---------------------------------------------------------------------------

    private void Welcome(Connection conn, Player? player)
    {
        conn.NeedsFullSnapshot = true;
        conn.SendText(JsonSerializer.Serialize(new
        {
            t = "welcome",
            you = new { slot = player?.Slot, host = player?.Token == HostToken, spectator = player is null, nickname = player?.Nickname },
            code = Code,
            raceId = RaceId,
            generation = Generation,
            phase = Phase.ToString(),
            hash = Track.Spec.Hash,
            serverTick = _sim?.Tick ?? 0,
            goTick = _sim?.GoTick ?? 0
        }, Json));
        conn.SendText(Roster());
    }

    private string PhaseMessage() => JsonSerializer.Serialize(new
    {
        t = "phase",
        phase = Phase.ToString(),
        raceId = RaceId,
        generation = Generation,
        serverTick = _sim?.Tick ?? 0,
        goTick = _sim?.GoTick ?? 0
    }, Json);

    private string Roster()
    {
        var cars = _sim?.Cars.ToDictionary(c => c.Slot);
        var bySlot = _players.Values.Where(p => p.Slot is not null).ToDictionary(p => p.Slot!.Value);
        var slots = Grid.Drivers.Select((d, i) =>
        {
            var human = bySlot.GetValueOrDefault(i);
            var car = cars?.GetValueOrDefault(i);
            return new
            {
                slot = i,
                d.Code,
                d.Name,
                d.Team,
                color = d.TeamColor,
                d.Number,
                d.FromSeason,
                kind = human is null ? "bot" : "human",
                nickname = human?.Nickname,
                ready = human?.Ready ?? false,
                loaded = human?.Loaded ?? false,
                connected = human?.Connected ?? false,
                host = human?.Token == HostToken,
                standIn = car is { Kind: CarKind.Human, StandIn: true },
                ping = human?.Connection?.PingMs,
                racing = car is not null
            };
        });
        return JsonSerializer.Serialize(new
        {
            t = "roster",
            phase = Phase.ToString(),
            settings = new { Settings.LapCount, Settings.MaxHumans, Settings.AllowBots, preset = Settings.Preset.ToString() },
            humans = bySlot.Count,
            spectators = _spectators.Count(s => s.Open),
            slots
        }, Json);
    }

    private void BroadcastRoster() => Broadcast(Roster());

    private void Broadcast(string json)
    {
        foreach (var p in _players.Values) p.Connection?.SendText(json);
        foreach (var s in _spectators) s.SendText(json);
    }

    private void Ping()
    {
        var now = Environment.TickCount64;
        foreach (var conn in _players.Values.Select(p => p.Connection).Concat(_spectators))
        {
            if (conn is null) continue;
            conn.PingSentAt = now;
            conn.SendText("{\"t\":\"ping\"}");
        }
    }

    private void BroadcastSnapshot(RaceSimulation sim)
    {
        var cars = sim.Cars.Select(sim.ToDto).ToArray();
        var full = ++_broadcasts % FullEvery == 0;
        uint dirty = 0, all = 0;
        foreach (var c in cars)
        {
            all |= 1u << c.SlotIndex;
            if (full || !_lastSent.TryGetValue(c.SlotIndex, out var last) || last != c) dirty |= 1u << c.SlotIndex;
            _lastSent[c.SlotIndex] = c;
        }
        var leaderLap = (byte)Math.Min(255, sim.Cars.Max(c => c.LapsDone));
        var unix = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        byte[]? fullBytes = null, deltaBytes = null;

        byte[] Encode(SnapshotKind kind, uint mask)
        {
            var snapshot = new RaceSnapshotDto(Generation, sim.Tick, unix, kind, Phase, (byte)cars.Length, leaderLap, mask, cars);
            var buffer = new byte[RaceSnapshotDto.MaxSize];
            return buffer[..snapshot.Write(buffer)];
        }

        foreach (var conn in _players.Values.Select(p => p.Connection).Concat(_spectators))
        {
            if (conn is null || !conn.Open) continue;
            if (full || conn.NeedsFullSnapshot)
            {
                conn.SendBinary(fullBytes ??= Encode(SnapshotKind.Full, all));
                conn.NeedsFullSnapshot = false;
            }
            else conn.SendBinary(deltaBytes ??= Encode(SnapshotKind.Delta, dirty));
        }
    }

    private int? FreeSlot()
    {
        var taken = _players.Values.Where(p => p.Slot is not null).Select(p => p.Slot!.Value).ToHashSet();
        for (var i = 0; i < Grid.Drivers.Count; i++) if (!taken.Contains(i)) return i;
        return null;
    }

    public static string? CleanNickname(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var clean = new string(name.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return clean.Length == 0 ? null : clean[..Math.Min(16, clean.Length)];
    }

    private static string? Str(JsonObject m, string key) => m[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    private static int Int(JsonObject m, string key, int fallback = -1) => m[key] is JsonValue v && v.TryGetValue<int>(out var i) ? i : fallback;
    private static bool Bool(JsonObject m, string key, bool fallback = false) => m[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : fallback;
}
