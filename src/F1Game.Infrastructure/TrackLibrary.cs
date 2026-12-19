using System.Collections.Concurrent;
using F1Compare.Core;
using F1Compare.Infrastructure;
using F1Game.Core.Track;

namespace F1Game.Infrastructure;

/// <summary>Builds and keeps the 3D track for each circuit layout.</summary>
public sealed class TrackLibrary(CircuitCatalog catalog, Terrain? terrain = null)
{
    private const double DefaultLength = 5000;
    private readonly ConcurrentDictionary<string, Lazy<TrackModel>> _tracks = new();

    public CircuitCatalog Catalog => catalog;

    public TrackModel? Find(string slug, string layoutId)
    {
        if (catalog.Find(slug) is not { } circuit || circuit.Layouts.All(l => l.Id != layoutId)) return null;
        return _tracks.GetOrAdd($"{slug}/{layoutId}", _ => new(() => Build(circuit, layoutId))).Value;
    }

    private TrackModel Build(Circuit circuit, string layoutId)
    {
        var aligned = catalog.AlignedLayouts(circuit);
        var layout = aligned[layoutId];
        var newest = circuit.Layouts[^1];

        // Older layouts are already in the newest layout's frame, so one scale fits them all.
        var newestLength = Perimeter(Outline.Sample(newest.Path, 1500));
        var metresPerUnit = (circuit.LengthMetres ?? DefaultLength) / newestLength;
        var outline = Outline.Sample(layout.Layout.Path, 1500).Select(layout.Transform.Apply).ToList();
        var length = Perimeter(outline) * metresPerUnit;
        metresPerUnit *= Math.Clamp(length, 1500, 26000) / length;

        var spec = TrackBuilder.Build(circuit.Slug, layoutId, circuit.Name, layout.Layout.SeasonsText, outline, metresPerUnit, circuit.AltitudeMetres,
            terrain?.For(circuit));
        return new TrackModel(spec);
    }

    private static double Perimeter(IReadOnlyList<Pt> points)
    {
        var total = 0.0;
        for (var i = 0; i < points.Count; i++) total += Math.Sqrt(Pt.Dist2(points[i], points[(i + 1) % points.Count]));
        return total;
    }
}
