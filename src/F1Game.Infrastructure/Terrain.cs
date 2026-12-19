using System.Text.Json;
using F1Compare.Core;
using F1Game.Core.Track;

namespace F1Game.Infrastructure;

/// <summary>
/// Real terrain heights along each circuit's GeoJSON line (fetched once from Open-Meteo, Copernicus DEM,
/// by tools/fetch_elevation.py). Points are in metres, east and south, so they match the drawings' axes.
/// </summary>
public sealed class Terrain
{
    private readonly List<(double Lat, double Lon, TerrainPoint[] Points)> _tracks = [];

    public Terrain(string folder)
    {
        var geo = Path.Combine(folder, "f1-circuits.geojson");
        var heights = Path.Combine(folder, "f1-circuits-elevation.json");
        if (!File.Exists(geo) || !File.Exists(heights)) return;
        var byId = JsonSerializer.Deserialize<Dictionary<string, double[]>>(File.ReadAllText(heights)) ?? [];
        using var json = JsonDocument.Parse(File.ReadAllText(geo));
        foreach (var f in json.RootElement.GetProperty("features").EnumerateArray())
        {
            var id = f.GetProperty("properties").GetProperty("id").GetString()!;
            var coords = f.GetProperty("geometry").GetProperty("coordinates").EnumerateArray().Select(c => (Lon: c[0].GetDouble(), Lat: c[1].GetDouble())).ToList();
            if (!byId.TryGetValue(id, out var h) || h.Length != coords.Count) continue;
            double lat0 = coords.Average(c => c.Lat), lon0 = coords.Average(c => c.Lon);
            var mPerLon = 111_320 * Math.Cos(lat0 * Math.PI / 180);
            var points = coords.Select((c, i) => new TerrainPoint((c.Lon - lon0) * mPerLon, -(c.Lat - lat0) * 110_540, h[i])).ToArray();
            _tracks.Add((lat0, lon0, points));
        }
    }

    /// <summary>The terrain line for a circuit, matched the same way the catalogue matches lengths (within about 5 km).</summary>
    public IReadOnlyList<TerrainPoint>? For(Circuit circuit) =>
        _tracks.Where(t => Math.Abs(t.Lat - circuit.Latitude) < 0.05 && Math.Abs(t.Lon - circuit.Longitude) < 0.05)
            .OrderBy(t => Math.Abs(t.Lat - circuit.Latitude) + Math.Abs(t.Lon - circuit.Longitude))
            .Select(t => t.Points).FirstOrDefault();
}
