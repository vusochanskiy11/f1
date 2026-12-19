using F1Compare.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;

namespace F1Game.Infrastructure;

public static class ServiceRegistration
{
    private const string UserAgent = "F1Track3D/1.0";

    public static IServiceCollection AddF1Game(this IServiceCollection services, string databasePath, string circuitsFolder)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(databasePath))!);
        services.AddDbContextFactory<GameDbContext>(o => o.UseSqlite($"Data Source={databasePath}"));
        services.AddHybridCache(o => o.DefaultEntryOptions = new HybridCacheEntryOptions
        {
            Expiration = TimeSpan.FromHours(12),
            LocalCacheExpiration = TimeSpan.FromHours(12)
        });

        services.AddSingleton<ApiLimiters>();
        services.AddHttpClient<GridSource>(c =>
        {
            c.BaseAddress = new Uri("https://api.jolpi.ca/ergast/f1/");
            c.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
            c.Timeout = TimeSpan.FromMinutes(3);
        }).AddHttpMessageHandler(sp => new RateLimitedHandler(sp.GetRequiredService<ApiLimiters>().Jolpica, sp.GetRequiredService<ApiLimiters>()));

        services.AddSingleton(_ => new CircuitCatalog(circuitsFolder));
        services.AddSingleton(_ => new Terrain(circuitsFolder));
        services.AddSingleton(sp => new TrackLibrary(sp.GetRequiredService<CircuitCatalog>(), sp.GetRequiredService<Terrain>()));
        services.AddSingleton<ResultStore>();
        return services;
    }

    public static async Task CreateGameDatabaseAsync(this IServiceProvider services)
    {
        await using var db = await services.GetRequiredService<IDbContextFactory<GameDbContext>>().CreateDbContextAsync();
        await db.Database.EnsureCreatedAsync();
    }
}
