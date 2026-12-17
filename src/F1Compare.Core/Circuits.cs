namespace F1Compare.Core;

/// <summary>A circuit and its layouts, as bundled with the app.</summary>
public sealed record Circuit(
    string Slug,
    string Name,
    string Country,
    double Latitude,
    double Longitude,
    IReadOnlyList<CircuitLayout> Layouts,
    int? LengthMetres,
    int? AltitudeMetres)
{
    /// <summary>Layout raced in a season, or null when the assets do not cover that season.</summary>
    public CircuitLayout? LayoutFor(int season, string raceName)
    {
        var matches = Layouts.Where(l => l.Seasons.Contains(season)).ToList();
        if (matches.Count < 2) return matches.FirstOrDefault();

        // Bahrain 2020 is the only season with two layouts: the Sakhir GP used the outer circuit.
        return raceName.Contains("Sakhir", StringComparison.OrdinalIgnoreCase)
            ? matches.MinBy(l => l.Seasons.Count)
            : matches.MaxBy(l => l.Seasons.Count);
    }
}

/// <param name="Path">SVG path data in a 500 x 500 box.</param>
public sealed record CircuitLayout(string Id, int Index, IReadOnlyList<int> Seasons, string SeasonsText, string Path);

public static class SeasonRanges
{
    /// <summary>Expands "1955-1956,1960" into individual years.</summary>
    public static IReadOnlyList<int> Parse(string text) =>
        text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .SelectMany(part =>
            {
                var ends = part.Split('-');
                var from = int.Parse(ends[0]);
                var to = ends.Length > 1 ? int.Parse(ends[1]) : from;
                return Enumerable.Range(from, to - from + 1);
            })
            .ToList();
}
