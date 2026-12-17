using F1Compare.Core;
using Microsoft.EntityFrameworkCore;

namespace F1Compare.Infrastructure;

/// <summary>Local store of downloaded race data. Safe to delete: it is rebuilt from the public APIs.</summary>
public class F1DbContext(DbContextOptions<F1DbContext> options) : DbContext(options)
{
    public DbSet<Race> Races => Set<Race>();
    public DbSet<RaceDetail> RaceDetails => Set<RaceDetail>();
    public DbSet<RaceEntry> RaceEntries => Set<RaceEntry>();
    public DbSet<SyncMark> SyncMarks => Set<SyncMark>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<Race>(race =>
        {
            race.Property(r => r.Id).ValueGeneratedNever();
            race.HasIndex(r => r.CircuitSlug);
        });

        model.Entity<RaceDetail>(detail =>
        {
            detail.HasKey(d => d.RaceId);
            detail.Property(d => d.RaceId).ValueGeneratedNever();
            detail.ComplexCollection(d => d.Neutralisations, b => b.ToJson());
        });

        model.Entity<RaceEntry>(entry =>
        {
            entry.HasKey(e => new { e.RaceId, e.Order });
            entry.ComplexCollection(e => e.Laps, b => b.ToJson());
            entry.ComplexCollection(e => e.PitStops, b => b.ToJson());
            entry.ComplexCollection(e => e.Stints, b => b.ToJson());
        });

        model.Entity<SyncMark>().HasKey(m => m.Name);
    }
}

public class SyncMark
{
    public required string Name { get; set; }
    public DateTime AtUtc { get; set; }
}
