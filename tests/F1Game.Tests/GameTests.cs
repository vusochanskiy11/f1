using Microsoft.EntityFrameworkCore;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using F1Compare.Core;
using F1Compare.Infrastructure;
using F1Game.Core.Physics;
using F1Game.Core.Protocol;
using F1Game.Core.Race;
using F1Game.Core.Track;
using F1Game.Infrastructure;

public sealed class Tracks
{
    public static readonly string Folder = Path.Combine(AppContext.BaseDirectory, "circuits");
    public static readonly Terrain Terrain = new(Folder);
    public static readonly TrackLibrary Library = new(new CircuitCatalog(Folder), Terrain);
    public static TrackModel Newest(string slug) => Library.Find(slug, Library.Catalog.Find(slug)!.Layouts[^1].Id)!;

    public static IReadOnlyList<GridDriver> Drivers(int count) =>
        Enumerable.Range(0, count).Select(i => new GridDriver($"d{i}", $"D{i:00}", $"Driver {i}", "Team", "#fff", i + 1, 1 - i / 19.0, 0.5, null)).ToList();

    public static RaceSimulation Race(TrackModel track, int cars, int laps, string? humanToken = null) =>
        new(track, PhysicsPreset.ArcadeSim, laps, Drivers(cars).Select((d, i) => (i, d, i == 0 ? humanToken : null, i == 0 ? humanToken : null)));

    /// <summary>Runs until the race ends or the limit passes; returns the simulation.</summary>
    public static RaceSimulation Run(RaceSimulation sim, int maxSeconds, Action<RaceSimulation>? each = null)
    {
        sim.BeginCountdown(1);
        while (sim.Phase != RacePhase.Finished && sim.Tick < maxSeconds * RaceSimulation.TicksPerSecond)
        {
            sim.Step();
            each?.Invoke(sim);
        }
        return sim;
    }
}

public class TrackBuilderTests
{
    [Fact]
    public void Every_layout_builds_a_closed_drivable_track()
    {
        var problems = new ConcurrentBag<string>();
        var layouts = Tracks.Library.Catalog.All.SelectMany(c => c.Layouts.Select(l => (c.Slug, l.Id))).ToList();
        Assert.Equal(160, layouts.Count);
        Parallel.ForEach(layouts, item =>
        {
            var t = Tracks.Library.Find(item.Slug, item.Id)!;
            if (t.Length is < 1400 or > 27000) problems.Add($"{item.Id}: length {t.Length:0}");
            if (t.SegLen.Max() > 8) problems.Add($"{item.Id}: gap of {t.SegLen.Max():0.0} m in the centreline");
            if (t.Spec.Grid.Length != 20) problems.Add($"{item.Id}: {t.Spec.Grid.Length} grid slots");
            foreach (var g in t.Spec.Grid)
            {
                var pos = t.Locate(g.X, g.Z, t.IndexAt(t.Length - 100));
                if (Math.Abs(pos.Offset) > t.HalfWidth) problems.Add($"{item.Id}: grid slot off the tarmac");
            }
            if (t.RunoffLeft.Concat(t.RunoffRight).Any(r => r is not -1 and (< 0.5 or > TrackBuilder.MaxRunoff))) problems.Add($"{item.Id}: bad run-off");
            if (t.Spec.Hash.Length != 12) problems.Add($"{item.Id}: no hash");
        });
        Assert.Empty(problems);
    }

    [Fact]
    public void Same_layout_gives_the_same_hash()
    {
        var a = Tracks.Newest("monza").Spec;
        var circuit = Tracks.Library.Catalog.Find("monza")!;
        var layout = Tracks.Library.Catalog.AlignedLayouts(circuit)[circuit.Layouts[^1].Id];
        var outline = Outline.Sample(layout.Layout.Path, 1500).Select(layout.Transform.Apply).ToList();
        var length = Enumerable.Range(0, outline.Count).Sum(i => Math.Sqrt(Pt.Dist2(outline[i], outline[(i + 1) % outline.Count])));
        var b = TrackBuilder.Build("monza", a.LayoutId, a.Name, a.Seasons, outline, circuit.LengthMetres!.Value / length, circuit.AltitudeMetres,
            Tracks.Terrain.For(circuit));
        Assert.Equal(a.Hash, b.Hash);
    }

    [Fact]
    public void Real_lap_length_is_kept()
    {
        var t = Tracks.Newest("spa-francorchamps");
        var real = Tracks.Library.Catalog.Find("spa-francorchamps")!.LengthMetres!.Value;
        Assert.InRange(t.Length, real * 0.96, real * 1.04);
    }

    [Fact]
    public void Suzuka_is_a_figure_of_eight_with_one_bridge()
    {
        var t = Tracks.Newest("suzuka");
        var bridge = Enumerable.Range(0, t.N).Select(i => t.Elevation[i] - t.Ground[i]).ToArray();
        var (top, below) = Crossing(t);
        Assert.InRange(t.Elevation[top] - t.Elevation[below], 7.5, 9);
        // One raised stretch: the bridge and its ramps, not the whole lap.
        Assert.InRange(bridge.Count(b => b > 0.3), 40, 160);
        // Walls on the bridge, so nobody drives off it.
        Assert.All(Enumerable.Range(0, t.N).Where(i => bridge[i] > 2), i => Assert.InRange(t.RunoffLeft[i], 0, 1.5));
        // The drawing's two loops are joined into one lap of the real length, not doubled back on itself.
        Assert.InRange(t.Length, 5500, 6000);
        Assert.DoesNotContain(t.RunoffLeft.Concat(t.RunoffRight), r => r < 0);
    }

    /// <summary>The closest pair of points on the bridge and on the road under it.</summary>
    internal static (int Top, int Below) Crossing(TrackModel t)
    {
        double D2(int a, int b) => (t.X[a] - t.X[b]) * (t.X[a] - t.X[b]) + (t.Z[a] - t.Z[b]) * (t.Z[a] - t.Z[b]);
        return Enumerable.Range(0, t.N).Where(i => t.Elevation[i] - t.Ground[i] > 0.3)
            .SelectMany(i => Enumerable.Range(0, t.N).Where(j => Math.Abs(t.Ahead(t.S[i], t.S[j])) > 300).Select(j => (i, j)))
            .MinBy(p => D2(p.i, p.j));
    }

    [Fact]
    public void The_old_Monza_crosses_the_banking_once()
    {
        var t = Tracks.Library.Find("monza", "monza-2")!;
        var raised = Enumerable.Range(0, t.N).Count(i => t.Elevation[i] - t.Ground[i] > 0.3);
        Assert.InRange(raised, 40, 160);
    }

    [Fact]
    public void Real_hills_come_from_the_terrain()
    {
        var spa = Tracks.Newest("spa-francorchamps");
        Assert.InRange(spa.Elevation.Max() - spa.Elevation.Min(), 60, 140);
        // Smooth enough to drive: no slope steeper than about 1 in 5.
        Assert.All(Enumerable.Range(0, spa.N), i => Assert.InRange(spa.SlopeAt(i), -0.2, 0.2));
        var monaco = Tracks.Newest("monaco");
        Assert.True(monaco.Elevation.Max() > 15, "Monaco climbs from the harbour to Casino Square.");
    }
}

public class PhysicsTests
{
    private static (CarState Car, TrackModel Track) OnGrid(string slug = "monza")
    {
        var t = Tracks.Newest(slug);
        var g = t.Spec.Grid[0];
        var c = new CarState { X = g.X, Z = g.Z, Heading = g.Yaw };
        var pos = t.Locate(c.X, c.Z, t.IndexAt(t.Length - 8));
        c.Seg = pos.Seg; c.S = pos.S; c.Offset = pos.Offset;
        return (c, t);
    }

    [Fact]
    public void Car_reaches_about_100_kmh_in_under_four_seconds_and_brakes_hard()
    {
        var (c, t) = OnGrid();
        var p = PhysicsParams.For(PhysicsPreset.ArcadeSim);
        var ticks = 0;
        while (c.VLong < 100 / 3.6 && ticks < 600) { CarPhysics.Step(ref c, new(0, 1, 0), t, p, 1, 1); ticks++; }
        Assert.InRange(ticks / 60.0, 1.8, 4.0);

        var start = c.S;
        while (c.VLong > 0) CarPhysics.Step(ref c, new(0, 0, 1), t, p, 1, 1);
        Assert.InRange(t.Ahead(start, c.S), 10, 40);
    }

    [Fact]
    public void Top_speed_is_plausible_and_slipstream_adds_to_it()
    {
        var p = PhysicsParams.For(PhysicsPreset.ArcadeSim);
        double Top(double drag)
        {
            // Drag balances drive at top speed; solve it the way the car does, tick by tick on a straight line.
            var v = 80.0;
            for (var i = 0; i < 60 * 120; i++) v += (Math.Min(p.MaxDrive, p.PowerPerMass / v) - p.DragK * drag * v * v - p.Rolling) * CarPhysics.Dt;
            return v * 3.6;
        }
        Assert.InRange(Top(1), 320, 350);
        Assert.True(Top(0.72) > Top(1) + 20);
    }

    [Fact]
    public void Barrier_stops_a_car_driving_straight_off_the_track()
    {
        var (c, t) = OnGrid();
        var p = PhysicsParams.For(PhysicsPreset.ArcadeSim);
        c.Heading += Math.PI / 2;
        for (var i = 0; i < 600; i++) CarPhysics.Step(ref c, new(0, 1, 0), t, p, 1, 1);
        Assert.True(Math.Abs(c.Offset) <= t.HalfWidth + TrackBuilder.MaxRunoff);
    }

    [Fact]
    public void Javascript_physics_matches_the_server()
    {
        var node = FindNode();
        if (node is null) return; // Node is not installed here; the mirror cannot be checked.

        var (start, t) = OnGrid("monaco");
        var p = PhysicsParams.For(PhysicsPreset.ArcadeSim);
        var inputs = Enumerable.Range(0, 900).Select(i => new CarInput(Math.Round(Math.Sin(i / 40.0) * 127) / 127, i % 300 < 220 ? 1 : 0, i % 300 >= 240 ? 1 : 0)).ToList();
        var c = start;
        var trace = new List<double[]>();
        foreach (var input in inputs)
        {
            CarPhysics.Step(ref c, input, t, p, 1, 1);
            trace.Add([c.X, c.Z, c.Heading, c.VLong, c.VLat]);
        }

        var dir = Directory.CreateTempSubdirectory("f1game-physics").FullName;
        var web = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "F1Game.Web", "wwwroot", "game"));
        File.WriteAllText(Path.Combine(dir, "input.json"), JsonSerializer.Serialize(new
        {
            spec = t.Spec,
            start = new { x = start.X, z = start.Z, heading = start.Heading, seg = start.Seg, s = start.S, offset = start.Offset },
            inputs = inputs.Select(i => new { steer = i.Steer, throttle = i.Throttle, brake = i.Brake })
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        File.WriteAllText(Path.Combine(dir, "run.mjs"), $$"""
            import { readFileSync } from 'node:fs';
            import { pathToFileURL } from 'node:url';
            const { TrackModel } = await import(pathToFileURL({{JsonSerializer.Serialize(Path.Combine(web, "track.js"))}}).href);
            const { PRESETS, newCar, step } = await import(pathToFileURL({{JsonSerializer.Serialize(Path.Combine(web, "physics.js"))}}).href);
            const data = JSON.parse(readFileSync(process.argv[2], 'utf8'));
            const track = new TrackModel(data.spec);
            const c = Object.assign(newCar(), data.start);
            const out = [];
            for (const input of data.inputs) { step(c, input, track, PRESETS.ArcadeSim, 1, 1); out.push([c.x, c.z, c.heading, c.vLong, c.vLat]); }
            console.log(JSON.stringify(out));
            """);
        var run = Process.Start(new ProcessStartInfo(node, $"\"{Path.Combine(dir, "run.mjs")}\" \"{Path.Combine(dir, "input.json")}\"") { RedirectStandardOutput = true, RedirectStandardError = true })!;
        var output = run.StandardOutput.ReadToEnd();
        var error = run.StandardError.ReadToEnd();
        run.WaitForExit();
        Assert.True(run.ExitCode == 0, error);
        Directory.Delete(dir, true);
        var js = JsonSerializer.Deserialize<double[][]>(output)!;
        Assert.Equal(trace.Count, js.Length);
        for (var i = 0; i < trace.Count; i++)
            for (var k = 0; k < 5; k++)
                Assert.True(Math.Abs(trace[i][k] - js[i][k]) < 1e-6, $"tick {i} value {k}: C# {trace[i][k]} JS {js[i][k]}");
    }

    private static string? FindNode()
    {
        var names = OperatingSystem.IsWindows() ? new[] { "node.exe" } : ["node"];
        return (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .SelectMany(dir => names.Select(n => Path.Combine(dir, n))).FirstOrDefault(File.Exists);
    }
}

public class RaceTests
{
    [Theory]
    [InlineData("monza", 70, 120)]
    [InlineData("monaco", 60, 110)]
    [InlineData("spa-francorchamps", 100, 160)]
    [InlineData("suzuka", 80, 150)]
    public void Twenty_bots_finish_a_lap_in_a_plausible_time(string slug, int fastest, int slowest)
    {
        var sim = Tracks.Run(Tracks.Race(Tracks.Newest(slug), 20, 1), 600);
        Assert.Equal(RacePhase.Finished, sim.Phase);
        var classified = sim.Classify();
        Assert.All(classified, c => Assert.True(c.Car.Finished, $"{c.Car.Driver.Code} did not finish ({c.Status})"));
        var winner = classified[0];
        Assert.InRange(winner.TotalMs!.Value / 1000.0, fastest, slowest);
        Assert.Equal("Finished", winner.Status);
        Assert.Equal(Enumerable.Range(1, 20), classified.Select(c => c.Position));
    }

    [Fact]
    public void Bots_get_round_every_layout()
    {
        var stuck = new ConcurrentBag<string>();
        var layouts = Tracks.Library.Catalog.All.SelectMany(c => c.Layouts.Select(l => (c.Slug, l.Id))).ToList();
        Parallel.ForEach(layouts, item =>
        {
            var t = Tracks.Library.Find(item.Slug, item.Id)!;
            var sim = Tracks.Run(Tracks.Race(t, 3, 1), (int)(t.Length / 20) + 60);
            var unfinished = sim.Cars.Where(c => !c.Finished).ToList();
            if (unfinished.Count > 0) stuck.Add($"{item.Id} ({t.Length:0} m): {unfinished.Count} not finished");
        });
        Assert.Empty(stuck);
    }

    [Fact]
    public void Driving_backwards_over_the_line_does_not_count_a_lap()
    {
        var t = Tracks.Newest("monza");
        var sim = Tracks.Race(t, 1, 3, "player-token-000001");
        sim.Cars[0].StandIn = false;
        sim.BeginCountdown(1);
        // Reverse slowly over the line and back again.
        for (var i = 0; i < 60 * 30; i++)
        {
            var seq = (uint)(i + 1);
            sim.Cars[0].Inputs.Enqueue(new ClientInputDto(seq, 0, 0, 0, 255, InputFlags.None, 0));
            sim.Step();
            sim.Step();
        }
        Assert.Equal(0, sim.Cars[0].LapsDone);
    }

    [Fact]
    public void A_teleport_across_the_lap_does_not_count()
    {
        var t = Tracks.Newest("monza");
        var sim = Tracks.Race(t, 1, 3);
        var car = sim.Cars[0];
        Tracks.Run(sim, 20);
        // Put the bot just short of the line from a quarter of the way round: checkpoints are missing.
        var (x, z, h) = t.PointAt(-30, 0);
        car.State.X = x; car.State.Z = z; car.State.Heading = h;
        var pos = t.Locate(x, z, t.IndexAt(t.Length - 30));
        car.State.Seg = pos.Seg; car.State.S = pos.S; car.State.Offset = pos.Offset;
        for (var i = 0; i < 300; i++) sim.Step();
        Assert.Equal(0, car.LapsDone);
    }

    [Fact]
    public void Lapped_cars_finish_when_they_next_cross_the_line()
    {
        var sim = Tracks.Run(Tracks.Race(Tracks.Newest("monaco"), 20, 3), 900);
        Assert.Equal(RacePhase.Finished, sim.Phase);
        Assert.All(sim.Cars, c => Assert.True(c.Finished));
        Assert.Equal(3, sim.Classify()[0].Car.LapsDone);
    }

    [Fact]
    public void A_disconnected_player_is_replaced_by_a_bot_then_retired_after_a_minute()
    {
        var sim = Tracks.Race(Tracks.Newest("monza"), 2, 5, "player-token-000001");
        var human = sim.Cars[0];
        human.StandIn = true;
        human.DisconnectedAtTick = 0;
        Tracks.Run(sim, 30);
        Assert.False(human.Retired);
        Assert.True(human.State.S > 100, "The stand-in should be driving.");
        Tracks.Run(sim, 70);
        Assert.True(human.Retired);
        Assert.Equal("Disconnected", sim.Classify().Single(c => c.Car == human).Status);
    }

    [Fact]
    public void Cars_on_the_bridge_do_not_hit_cars_underneath()
    {
        var t = Tracks.Newest("suzuka");
        var (top, below) = TrackBuilderTests.Crossing(t);
        var sim = Tracks.Race(t, 2, 1);
        Tracks.Run(sim, 5);
        void Put(RaceCar car, int i)
        {
            car.State.X = t.X[i]; car.State.Z = t.Z[i]; car.State.Heading = Math.Atan2(t.Tz[i], t.Tx[i]);
            car.State.Seg = i; car.State.S = t.S[i]; car.State.Offset = 0; car.State.VLong = car.State.VLat = 0;
        }
        Put(sim.Cars[0], top);
        Put(sim.Cars[1], below);
        var (x0, z0, x1, z1) = (sim.Cars[0].State.X, sim.Cars[0].State.Z, sim.Cars[1].State.X, sim.Cars[1].State.Z);
        var gap = Math.Sqrt((x0 - x1) * (x0 - x1) + (z0 - z1) * (z0 - z1));
        Assert.True(gap < 2, $"The two roads should cross here, but the cars are {gap:0.0} m apart.");
        sim.Step();
        // Neither car was shoved sideways by the other.
        Assert.InRange(Math.Abs(sim.Cars[0].State.Offset), 0, 0.3);
        Assert.InRange(Math.Abs(sim.Cars[1].State.Offset), 0, 0.3);
    }

    [Fact]
    public void A_player_who_leaves_is_retired_at_once()
    {
        var sim = Tracks.Race(Tracks.Newest("monza"), 2, 3, "player-token-000001");
        Tracks.Run(sim, 10);
        sim.Withdraw(sim.Cars[0]);
        Assert.True(sim.Cars[0].Retired);
        Assert.Equal("Retired", sim.Classify().Single(c => c.Car == sim.Cars[0]).Status);
    }

    [Fact]
    public void Snapshot_flags_mark_bots_and_stand_ins()
    {
        var sim = Tracks.Race(Tracks.Newest("monza"), 2, 1, "player-token-000001");
        Assert.True(sim.ToDto(sim.Cars[0]).Flags.HasFlag(CarFlags.AiStandIn));
        Assert.True(sim.ToDto(sim.Cars[1]).Flags.HasFlag(CarFlags.IsBot));
    }
}

public class WireTests
{
    [Fact]
    public void Input_round_trips_in_14_bytes()
    {
        var input = new ClientInputDto(123456, 789, Quantization.ToSteer(-0.5), Quantization.ToUnitByte(1), 0, InputFlags.Drs | InputFlags.ResetCar, 65000);
        var buffer = new byte[ClientInputDto.Size];
        input.Write(buffer);
        Assert.True(ClientInputDto.TryRead(buffer, out var back));
        Assert.Equal(input, back);
        Assert.False(ClientInputDto.TryRead(new byte[13], out _));
    }

    [Fact]
    public void Delta_snapshot_carries_only_dirty_cars()
    {
        CarStateDto Car(byte slot) => new(slot, 7, 123456, -98765, Quantization.ToYawCentideg(3.1), 905, -250, 0.4567f, 2, 3, (byte)(slot + 1), CarFlags.IsBot | CarFlags.DrsActive, -45);
        var cars = Enumerable.Range(0, 20).Select(i => Car((byte)i)).ToArray();
        var snap = new RaceSnapshotDto(3, 4242, 1_700_000_000_000, SnapshotKind.Delta, RacePhase.Racing, 20, 2, (1u << 4) | (1u << 19), cars);
        var buffer = new byte[RaceSnapshotDto.MaxSize];
        var length = snap.Write(buffer);
        Assert.Equal(RaceSnapshotDto.HeaderSize + 2 * CarStateDto.Size, length);
        var back = RaceSnapshotDto.Read(buffer.AsSpan(0, length));
        Assert.Equal(new[] { cars[4], cars[19] }, back.Cars);
        Assert.Equal((snap.Generation, snap.ServerTick, snap.ServerUnixMs, snap.Phase), (back.Generation, back.ServerTick, back.ServerUnixMs, back.Phase));
    }

    [Theory]
    [InlineData(Math.PI, -18000)]
    [InlineData(-Math.PI / 2, -9000)]
    [InlineData(3 * Math.PI, -18000)]
    [InlineData(0.01, 57)]
    public void Yaw_wraps_into_range(double radians, short expected) => Assert.Equal(expected, Quantization.ToYawCentideg(radians));
}

public class GridTests
{
    private static RealEntry E(string id, int grid, int classified) => new(id, id.ToUpperInvariant()[..3], id, "Team", "#fff", classified, grid, classified);

    [Fact]
    public void Grid_follows_the_real_starting_order_with_pit_lane_starters_last()
    {
        var main = new[] { E("alonso", 3, 1), E("button", 0, 2), E("coulthard", 1, 3), E("diniz", 2, 4) };
        var grid = GridBuilder.Build(2000, main, []);
        Assert.Equal(["coulthard", "diniz", "alonso", "button"], grid.Select(d => d.DriverId));
        Assert.Equal(1, grid.First(d => d.DriverId == "alonso").Pace);
    }

    [Fact]
    public void Short_grids_are_topped_up_from_other_seasons_without_repeats()
    {
        var main = Enumerable.Range(0, 12).Select(i => E($"main{i:00}", i + 1, i + 1)).ToList();
        var other = Enumerable.Range(0, 15).Select(i => E(i < 3 ? $"main{i:00}" : $"other{i:00}", i + 1, i + 1)).ToList();
        var grid = GridBuilder.Build(1955, main, [(1956, other)]);
        Assert.Equal(20, grid.Count);
        Assert.Equal(20, grid.Select(d => d.DriverId).Distinct().Count());
        Assert.All(grid.Skip(12), d => Assert.Equal(1956, d.FromSeason));
        Assert.All(grid.Take(12), d => Assert.Null(d.FromSeason));
    }

    [Fact]
    public void Unknown_teams_still_get_a_colour() => Assert.Matches("^#[0-9a-f]{6}$", GridBuilder.TeamColor("some_new_team"));
}

public class ExportTests
{
    [Theory]
    [InlineData("Plain", "Plain")]
    [InlineData("Smith, John", "\"Smith, John\"")]
    [InlineData("=HYPERLINK(\"x\")", "\"'=HYPERLINK(\"\"x\"\")\"")]
    [InlineData("-12.5", "-12.5")]
    [InlineData("+1 lap", "'+1 lap")]
    public void Csv_cells_are_quoted_and_formulas_defused(string cell, string expected) => Assert.Equal(expected, ResultStore.Escape(cell));

    [Fact]
    public void A_finished_race_exports_to_csv_and_json()
    {
        var sim = Tracks.Run(Tracks.Race(Tracks.Newest("monaco"), 4, 1), 300);
        var grid = new GridSet(2024, "Monaco Grand Prix", Tracks.Drivers(4), null);
        var saved = ResultStore.FromSimulation(Guid.NewGuid(), "MON-ABC", sim, grid, DateTime.UtcNow.AddMinutes(-2));
        var csv = ResultStore.ToCsv(saved).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(5, csv.Length);
        Assert.StartsWith("Position,Number,Code", csv[0]);
        using var json = JsonDocument.Parse(ResultStore.ToJson(saved));
        Assert.Equal(4, json.RootElement.GetProperty("classification").GetArrayLength());
        Assert.True(json.RootElement.GetProperty("keyframes").GetArrayLength() > 10);
    }

    [Fact]
    public async Task Results_are_stored_in_the_game_database()
    {
        var path = Path.Combine(Path.GetTempPath(), $"f1game-{Guid.NewGuid():N}.db");
        var options = new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<GameDbContext>().UseSqlite($"Data Source={path};Pooling=False").Options;
        var factory = new TestFactory(options);
        await using (var db = factory.CreateDbContext()) await db.Database.EnsureCreatedAsync();
        var store = new ResultStore(factory);
        var sim = Tracks.Run(Tracks.Race(Tracks.Newest("monaco"), 3, 1), 300);
        var saved = ResultStore.FromSimulation(Guid.NewGuid(), "MON-ABC", sim, new GridSet(2024, "Monaco Grand Prix", Tracks.Drivers(3), "note"), DateTime.UtcNow);
        await store.SaveAsync(saved, CancellationToken.None);
        var back = await store.FindAsync(saved.Id, CancellationToken.None);
        Assert.NotNull(back);
        Assert.Equal(3, back.Entries.Count);
        Assert.Equal(saved.Entries[0].LapTimes, back.Entries[0].LapTimes);
        File.Delete(path);
    }

    private sealed class TestFactory(Microsoft.EntityFrameworkCore.DbContextOptions<GameDbContext> options) : Microsoft.EntityFrameworkCore.IDbContextFactory<GameDbContext>
    {
        public GameDbContext CreateDbContext() => new(options);
    }
}
