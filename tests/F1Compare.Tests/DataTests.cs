using System.Net;
using System.Text;
using F1Compare.Core;
using F1Compare.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace F1Compare.Tests;

public sealed class DataTests : IAsyncLifetime
{
    private static readonly string Circuits = Path.Combine(AppContext.BaseDirectory, "circuits");
    private readonly string _folder = Directory.CreateTempSubdirectory("f1compare-").FullName;
    private ServiceProvider _services = null!;

    public async Task InitializeAsync()
    {
        var services = new ServiceCollection().AddLogging().AddF1Data(Path.Combine(_folder, "test.db"), Circuits);
        services.ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => new FakeApis()));
        _services = services.BuildServiceProvider();
        await _services.CreateF1DatabaseAsync();
    }

    public async Task DisposeAsync()
    {
        await _services.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, true);
    }

    [Fact]
    public void Every_bundled_layout_has_a_drawing_and_every_jolpica_id_maps()
    {
        var catalog = _services.GetRequiredService<CircuitCatalog>();
        Assert.Equal(78, catalog.All.Count);
        Assert.Equal(160, catalog.All.Sum(c => c.Layouts.Count));
        Assert.All(catalog.All.SelectMany(c => c.Layouts), l => Assert.Equal(140, LayoutGeometry.Sample(l.Path).Count));
        Assert.Equal("las-vegas", catalog.SlugForJolpica("vegas"));
        Assert.Equal("caesars-palace", catalog.SlugForJolpica("las_vegas"));
        Assert.Equal("brands-hatch", catalog.SlugForJolpica("brands_hatch"));
        Assert.Null(catalog.SlugForJolpica("nowhere"));
    }

    [Fact]
    public void Sakhir_2020_uses_the_outer_layout()
    {
        var bahrain = _services.GetRequiredService<CircuitCatalog>().Find("bahrain")!;
        Assert.Equal("bahrain-1", bahrain.LayoutFor(2020, "Bahrain Grand Prix")!.Id);
        Assert.Equal("bahrain-3", bahrain.LayoutFor(2020, "Sakhir Grand Prix")!.Id);
    }

    [Fact]
    public async Task Races_are_downloaded_stored_and_compared()
    {
        var ct = CancellationToken.None;
        var store = _services.GetRequiredService<RaceStore>();
        var catalog = _services.GetRequiredService<CircuitCatalog>();
        var winners = await _services.GetRequiredService<JolpicaClient>().GetAllWinnersAsync(catalog.SlugForJolpica, ct);
        await store.SaveCatalogueAsync(winners, ct);

        var monza = catalog.Find("monza")!;
        var races = await store.ResolveAsync("monza", [new(2024, null)], ct);
        Assert.Equal([202416], await store.MissingAsync(races.Select(r => r.Id), ct));

        var worker = _services.GetServices<IHostedService>().OfType<RaceSyncWorker>().Single();
        await worker.StartAsync(ct);
        var states = new List<SyncState>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await foreach (var p in _services.GetRequiredService<SyncQueue>().DownloadAsync([202416], timeout.Token)) states.Add(p.State);
        await worker.StopAsync(ct);
        Assert.Equal(SyncState.Done, states[^1]);
        Assert.True(Assert.Single(await store.RacesAtAsync("monza", ct)).Downloaded);

        var race = Assert.Single((await store.CompareAsync(monza, races, ct)).Races);
        Assert.Equal("monza-7", race.LayoutId);
        Assert.Equal(2664, race.Finishers[1].GapMs);
        Assert.Equal(new DataCoverage(true, true, true, true, true, false), race.Coverage);
        Assert.Equal("HARD", race.Stints[0].Stints[1].Compound);
        Assert.Equal(27_557, race.Sectors[0].Ms);
        Assert.Equal((2, 3), (race.Neutralisations.Single().StartLap, race.Neutralisations.Single().EndLap));
        Assert.Equal([88_000, 172_000, 256_000], race.Traces[0].CumulativeMs);
    }

    /// <summary>Trimmed-down responses in the format the real services return.</summary>
    private sealed class FakeApis : HttpMessageHandler
    {
        private const string RaceHead = """ "season":"2024","round":"16","raceName":"Italian Grand Prix","date":"2024-09-01","Circuit":{"circuitId":"monza"} """;

        private static string Result(string number, string position, string id, string name, string millis) =>
            $$$"""{"number":"{{{number}}}","position":"{{{position}}}","positionText":"{{{position}}}","Driver":{"driverId":"{{{id}}}","code":"{{{id[..3].ToUpperInvariant()}}}","givenName":"A","familyName":"{{{name}}}"},"Constructor":{"name":"Team"},"grid":"4","laps":"3","status":"Finished","Time":{"millis":"{{{millis}}}"}}""";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("F1TrackCompare/1.0", request.Headers.UserAgent.ToString());
            string first = Result("16", "1", "leclerc", "Leclerc", "256000"), second = Result("81", "2", "piastri", "Piastri", "258664");
            var body = request.RequestUri!.AbsolutePath switch
            {
                "/ergast/f1/results/1/" => Races($"\"Results\":[{first}]"),
                "/ergast/f1/2024/16/results/" => Races($"\"Results\":[{first},{second}]"),
                "/ergast/f1/2024/16/laps/" => Races("\"Laps\":[" + string.Join(",", new[] { "1:28.000", "1:24.000", "1:24.000" }.Select((t, i) =>
                    $$"""{"number":"{{i + 1}}","Timings":[{"driverId":"leclerc","time":"{{t}}","position":"1"}]}""")) + "]"),
                "/ergast/f1/2024/16/pitstops/" => Races("\"PitStops\":[{\"driverId\":\"leclerc\",\"lap\":\"1\",\"duration\":\"23.1\"}]"),
                "/v1/sessions" => """[{"session_key":9590,"date_start":"2024-09-01T13:00:00+00:00","is_cancelled":false}]""",
                "/v1/stints" => """[{"driver_number":16,"lap_start":1,"lap_end":1,"compound":"MEDIUM","tyre_age_at_start":0},{"driver_number":16,"lap_start":2,"lap_end":3,"compound":"HARD","tyre_age_at_start":0}]""",
                "/v1/laps" => """[{"driver_number":16,"lap_number":2,"duration_sector_1":27.557,"duration_sector_2":28.771,"duration_sector_3":null}]""",
                "/v1/race_control" => """[{"lap_number":2,"message":"SAFETY CAR DEPLOYED"},{"lap_number":3,"message":"SAFETY CAR IN THIS LAP"}]""",
                var other => throw new InvalidOperationException(other)
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }

        private static string Races(string content) => "{\"MRData\":{\"total\":\"1\",\"RaceTable\":{\"Races\":[{" + RaceHead + "," + content + "}]}}}";
    }
}
