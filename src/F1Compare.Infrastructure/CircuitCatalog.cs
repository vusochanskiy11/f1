using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using F1Compare.Core;

namespace F1Compare.Infrastructure;

/// <summary>Loads the bundled circuit drawings and metadata.</summary>
public sealed partial class CircuitCatalog
{
    /// <summary>Jolpica circuit ids that differ from the drawing ids by more than an underscore.</summary>
    private static readonly Dictionary<string, string> SlugByJolpicaId = new()
    {
        ["albert_park"] = "melbourne",
        ["americas"] = "austin",
        ["boavista"] = "porto",
        ["charade"] = "clermont-ferrand",
        ["essarts"] = "rouen",
        ["galvez"] = "buenos-aires",
        ["george"] = "east-london",
        ["las_vegas"] = "caesars-palace",
        ["lemans"] = "bugatti",
        ["losail"] = "lusail",
        ["okayama"] = "aida",
        ["red_bull_ring"] = "spielberg",
        ["ricard"] = "paul-ricard",
        ["rodriguez"] = "mexico-city",
        ["spa"] = "spa-francorchamps",
        ["tremblant"] = "mont-tremblant",
        ["vegas"] = "las-vegas",
        ["villeneuve"] = "montreal"
    };

    [GeneratedRegex("<path d=\"([^\"]+)\"")]
    private static partial Regex PathData();

    private readonly Dictionary<string, Circuit> _bySlug;
    private readonly ConcurrentDictionary<string, Lazy<IReadOnlyDictionary<string, AlignedLayout>>> _aligned = new();

    private readonly ConcurrentDictionary<string, string> _thumbnails = new();

    public IReadOnlyList<Circuit> All { get; }

    public CircuitCatalog(string folder)
    {
        var lengths = ReadGeoJson(Path.Combine(folder, "f1-circuits.geojson"));
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "circuits.json")));
        All = json.RootElement.EnumerateArray().Select(c =>
        {
            double lat = c.GetProperty("latitude").GetDouble(), lon = c.GetProperty("longitude").GetDouble();
            var layouts = c.GetProperty("layouts").EnumerateArray().Select((l, i) =>
            {
                var id = l.GetProperty("layoutId").GetString()!;
                var seasons = l.GetProperty("seasons").GetString()!;
                var svg = File.ReadAllText(Path.Combine(folder, "svg", id + ".svg"));
                return new CircuitLayout(id, i + 1, SeasonRanges.Parse(seasons),
                    seasons.Replace("-", "–").Replace(",", ", "), PathData().Match(svg).Groups[1].Value);
            }).ToList();

            // The GeoJSON set has no shared id; tracks within about 5 km are the same venue.
            var near = lengths.Where(g => Math.Abs(g.Lat - lat) < 0.05 && Math.Abs(g.Lon - lon) < 0.05)
                .OrderBy(g => Math.Abs(g.Lat - lat) + Math.Abs(g.Lon - lon)).FirstOrDefault();
            return new Circuit(c.GetProperty("id").GetString()!, c.GetProperty("name").GetString()!,
                Country(c.GetProperty("countryId").GetString()!), lat, lon, layouts, near?.Length, near?.Altitude);
        }).OrderBy(c => c.Name, StringComparer.InvariantCulture).ToList();
        _bySlug = All.ToDictionary(c => c.Slug);
    }

    /// <summary>Simplified path of the newest layout, small enough to put every circuit on one page.</summary>
    public string Thumbnail(Circuit circuit) =>
        _thumbnails.GetOrAdd(circuit.Slug, _ => LayoutGeometry.ToPath(LayoutGeometry.Sample(circuit.Layouts[^1].Path, 220)) + "Z");

    public Circuit? Find(string? slug) => slug is null ? null : _bySlug.GetValueOrDefault(slug);

    public string? SlugForJolpica(string circuitId)
    {
        var slug = SlugByJolpicaId.GetValueOrDefault(circuitId) ?? circuitId.Replace('_', '-');
        return _bySlug.ContainsKey(slug) ? slug : null;
    }

    /// <summary>Jolpica circuit id for a drawing slug.</summary>
    public static string JolpicaIdForSlug(string slug) =>
        SlugByJolpicaId.FirstOrDefault(p => p.Value == slug).Key ?? slug.Replace('-', '_');

    /// <summary>All layouts of a circuit moved into the frame of its newest one, keyed by layout id.</summary>
    public IReadOnlyDictionary<string, AlignedLayout> AlignedLayouts(Circuit circuit) =>
        _aligned.GetOrAdd(circuit.Slug, _ => new(() => Align(circuit))).Value;

    private static Dictionary<string, AlignedLayout> Align(Circuit circuit)
    {
        var result = new Dictionary<string, AlignedLayout>();
        AlignedLayout? newer = null;

        // Work backwards: neighbouring eras share the most tarmac, so each layout is fitted to the next one.
        foreach (var layout in circuit.Layouts.Reverse())
        {
            var points = LayoutGeometry.Sample(layout.Path);
            var transform = newer is null ? Similarity.Identity : LayoutGeometry.Align(points, newer.Points);
            newer = new(layout, transform, LayoutGeometry.Sample(layout.Path, 400).Select(transform.Apply).ToList());
            result[layout.Id] = newer;
        }
        return result;
    }

    private static List<GeoTrack> ReadGeoJson(string path)
    {
        using var json = JsonDocument.Parse(File.ReadAllText(path));
        return json.RootElement.GetProperty("features").EnumerateArray().Select(f =>
        {
            var p = f.GetProperty("properties");
            var points = f.GetProperty("geometry").GetProperty("coordinates").EnumerateArray()
                .Select(c => (Lon: c[0].GetDouble(), Lat: c[1].GetDouble())).ToList();
            return new GeoTrack(points.Average(x => x.Lat), points.Average(x => x.Lon), p.GetProperty("length").GetInt32(), p.GetProperty("altitude").GetInt32());
        }).ToList();
    }

    private static string Country(string id) => id switch
    {
        "united-states-of-america" => "United States",
        _ => CultureInfo.InvariantCulture.TextInfo.ToTitleCase(id.Replace('-', ' '))
    };

    private sealed record GeoTrack(double Lat, double Lon, int Length, int Altitude);
}

/// <param name="Points">Evenly spaced points, already transformed.</param>
public sealed record AlignedLayout(CircuitLayout Layout, Similarity Transform, IReadOnlyList<Pt> Points);
