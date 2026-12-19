namespace F1Game.Core.Race;

/// <summary>A driver who fills one of the grid slots.</summary>
/// <param name="Pace">0 (slowest) to 1 (fastest), from the real race result.</param>
/// <param name="FromSeason">Set when the driver was borrowed from another season to fill the grid.</param>
public sealed record GridDriver(
    string DriverId, string Code, string Name, string Team, string TeamColor, int Number,
    double Pace, double Aggression, int? FromSeason);

/// <summary>A real race's entrants, in classification order.</summary>
public sealed record RealEntry(string DriverId, string Code, string Name, string Team, string TeamColor, int Number, int Grid, int Classified);

/// <summary>The 20-car grid for a game, with the race it came from.</summary>
public sealed record GridSet(int Season, string RaceName, IReadOnlyList<GridDriver> Drivers, string? Note);

public static class GridBuilder
{
    public const int Size = 20;

    /// <summary>
    /// Orders the main race by its real starting grid, keeps the first 20, and tops up from the
    /// other races (nearest season first) when it had fewer starters.
    /// </summary>
    public static IReadOnlyList<GridDriver> Build(int season, IReadOnlyList<RealEntry> main, IEnumerable<(int Season, IReadOnlyList<RealEntry> Entries)> fillers)
    {
        var drivers = new List<GridDriver>();
        var seen = new HashSet<string>();
        Add(main, null);
        foreach (var (otherSeason, entries) in fillers)
        {
            if (drivers.Count >= Size) break;
            Add(entries, otherSeason == season ? null : otherSeason);
        }
        return drivers;

        void Add(IReadOnlyList<RealEntry> entries, int? from)
        {
            var count = Math.Max(1, entries.Count);
            // Pit-lane starters (grid 0) go to the back.
            foreach (var e in entries.OrderBy(e => e.Grid <= 0 ? int.MaxValue : e.Grid).ThenBy(e => e.Classified))
            {
                if (drivers.Count >= Size) return;
                if (!seen.Add(e.DriverId)) continue;
                var pace = 1 - (double)(Math.Min(e.Classified, e.Grid <= 0 ? count : e.Grid) - 1) / Math.Max(1, Math.Min(count, Size) - 1);
                drivers.Add(new(e.DriverId, e.Code, e.Name, e.Team, e.TeamColor, e.Number,
                    Math.Clamp(pace, 0, 1), Aggression(e.DriverId), from));
            }
        }
    }

    private static double Aggression(string id)
    {
        var hash = 7;
        foreach (var c in id) hash = unchecked(hash * 31 + c);
        return 0.3 + (Math.Abs(hash) % 1000) / 1000.0 * 0.6;
    }

    /// <summary>Approximate livery colours by constructor id; unknown teams get a stable colour from their name.</summary>
    public static string TeamColor(string constructorId) => constructorId switch
    {
        "ferrari" => "#dc0000",
        "mercedes" => "#27f4d2",
        "red_bull" => "#3671c6",
        "mclaren" => "#ff8000",
        "aston_martin" => "#229971",
        "alpine" => "#ff87bc",
        "williams" => "#1868db",
        "rb" or "alphatauri" or "toro_rosso" => "#6692ff",
        "sauber" or "alfa" or "kick_sauber" => "#52e252",
        "haas" => "#b6babd",
        "cadillac" => "#c8a24a",
        "audi" => "#ff2d00",
        "renault" => "#fff500",
        "lotus_f1" => "#ffb800",
        "force_india" or "racing_point" => "#f596c8",
        "jordan" => "#f5d300",
        "benetton" => "#00a6e0",
        "brabham" => "#ffffff",
        "tyrrell" => "#003f8a",
        "lotus" or "team_lotus" => "#0a6e3c",
        "brm" => "#3c5a3a",
        "cooper" => "#1e5b2e",
        "maserati" => "#b22222",
        "alfa_romeo" => "#9b0000",
        "vanwall" => "#0b5e3a",
        "ligier" => "#2f6ad3",
        "march" => "#e04a2a",
        "jaguar" => "#0b6b3a",
        "bar" => "#d8d8d8",
        "toyota" => "#e8e8e8",
        "honda" => "#f0f0f0",
        "minardi" => "#222222",
        "arrows" => "#ff7a00",
        "stewart" => "#f0f0f0",
        "prost" => "#1a3e9b",
        "super_aguri" => "#d00000",
        "spyker" or "midland" => "#ff6a00",
        "caterham" => "#0b6e3a",
        "marussia" or "manor" or "virgin" => "#c8102e",
        "hrt" => "#a68a5b",
        _ => FromName(constructorId)
    };

    private static string FromName(string id)
    {
        var hash = 11;
        foreach (var c in id) hash = unchecked(hash * 33 + c);
        var hue = Math.Abs(hash) % 360;
        return Hsl(hue, 0.65, 0.5);
    }

    private static string Hsl(double h, double s, double l)
    {
        var c = (1 - Math.Abs(2 * l - 1)) * s;
        var x = c * (1 - Math.Abs(h / 60 % 2 - 1));
        var m = l - c / 2;
        var (r, g, b) = h switch
        {
            < 60 => (c, x, 0.0), < 120 => (x, c, 0.0), < 180 => (0.0, c, x),
            < 240 => (0.0, x, c), < 300 => (x, 0.0, c), _ => (c, 0.0, x)
        };
        return $"#{(int)((r + m) * 255):x2}{(int)((g + m) * 255):x2}{(int)((b + m) * 255):x2}";
    }
}
