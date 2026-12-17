using System.Threading.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;

namespace F1Compare.Infrastructure;

public static class ServiceRegistration
{
    private const string UserAgent = "F1TrackCompare/1.0";

    public static IServiceCollection AddF1Data(this IServiceCollection services, string databasePath, string circuitsFolder)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(databasePath))!);
        services.AddDbContextFactory<F1DbContext>(o => o.UseSqlite($"Data Source={databasePath}"));
        services.AddHybridCache(o => o.DefaultEntryOptions = new HybridCacheEntryOptions
        {
            Expiration = TimeSpan.FromHours(12),
            LocalCacheExpiration = TimeSpan.FromHours(12)
        });

        services.AddSingleton<ApiLimiters>();
        services.AddHttpClient<JolpicaClient>(c => Configure(c, "https://api.jolpi.ca/ergast/f1/"))
            .AddHttpMessageHandler(sp => Limit(sp, l => l.Jolpica));
        services.AddHttpClient<OpenF1Client>(c => Configure(c, "https://api.openf1.org/v1/"))
            .AddHttpMessageHandler(sp => Limit(sp, l => l.OpenF1));

        services.AddSingleton(_ => new CircuitCatalog(circuitsFolder));
        services.AddSingleton<RaceStore>();
        services.AddSingleton<SyncQueue>();
        services.AddHostedService<RaceSyncWorker>();
        services.AddHostedService<CatalogueSyncWorker>();
        return services;
    }

    private static RateLimitedHandler Limit(IServiceProvider services, Func<ApiLimiters, RateLimiter> pick)
    {
        var limiters = services.GetRequiredService<ApiLimiters>();
        return new(pick(limiters), limiters);
    }

    private static void Configure(HttpClient client, string baseAddress)
    {
        client.BaseAddress = new Uri(baseAddress);
        client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        // Includes time spent waiting for the rate limiter.
        client.Timeout = TimeSpan.FromMinutes(3);
    }

    public static async Task CreateF1DatabaseAsync(this IServiceProvider services)
    {
        await using var db = await services.GetRequiredService<IDbContextFactory<F1DbContext>>().CreateDbContextAsync();
        await db.Database.EnsureCreatedAsync();
    }
}
