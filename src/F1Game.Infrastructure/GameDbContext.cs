using Microsoft.EntityFrameworkCore;

namespace F1Game.Infrastructure;

/// <summary>The game's own database: finished races and their classification.</summary>
public sealed class GameDbContext(DbContextOptions<GameDbContext> options) : DbContext(options)
{
    public DbSet<SavedRace> Races => Set<SavedRace>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<SavedRace>(e =>
        {
            e.HasKey(r => r.Id);
            e.HasIndex(r => r.FinishedUtc);
            e.ComplexCollection(r => r.Entries, c => c.ToJson());
        });
    }
}

public class SavedRace
{
    public Guid Id { get; set; }
    public required string RoomCode { get; set; }
    public required string TrackSlug { get; set; }
    public required string LayoutId { get; set; }
    public required string TrackName { get; set; }
    public required string LayoutSeasons { get; set; }
    public int Season { get; set; }
    public required string RaceName { get; set; }
    public string? GridNote { get; set; }
    public int LapCount { get; set; }
    public required string Preset { get; set; }
    public double LengthM { get; set; }
    public DateTime StartedUtc { get; set; }
    public DateTime FinishedUtc { get; set; }
    public List<SavedEntry> Entries { get; set; } = [];

    /// <summary>One frame a second: [second, then slot, x dm, z dm, distance dm for each car].</summary>
    public required string KeyframesJson { get; set; }
}

public class SavedEntry
{
    public int Position { get; set; }
    public int Slot { get; set; }
    public required string Code { get; set; }
    public required string Name { get; set; }
    public required string Team { get; set; }
    public required string TeamColor { get; set; }
    public int Number { get; set; }
    /// <summary>Human or Bot.</summary>
    public required string Kind { get; set; }
    public string? Nickname { get; set; }
    public int Laps { get; set; }
    public long? TotalMs { get; set; }
    public long? GapMs { get; set; }
    public int? BestLapMs { get; set; }
    public int? BestLapNumber { get; set; }
    public int PenaltySeconds { get; set; }
    public int Warnings { get; set; }
    public required string Status { get; set; }
    public int? FromSeason { get; set; }
    public List<int> LapTimes { get; set; } = [];
}
