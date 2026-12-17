using System.Globalization;

namespace F1Compare.Core;

/// <summary>
/// A race picked in a compare URL: "2024", or "2020.5" to name the round when a circuit
/// hosted two races in one season.
/// </summary>
public readonly record struct RaceToken(int Season, int? Round)
{
    public static bool TryParse(string text, out RaceToken token)
    {
        token = default;
        var parts = text.Trim().Split('.');
        if (parts.Length > 2 || !TryInt(parts[0], out var season) || season is < 1950 or > 2100) return false;
        if (parts.Length == 1) { token = new(season, null); return true; }
        if (!TryInt(parts[1], out var round) || round is < 1 or > 99) return false;
        token = new(season, round);
        return true;
    }

    /// <summary>Parses comma-separated and repeated values, dropping duplicates.</summary>
    public static bool TryParseList(IEnumerable<string?> values, out IReadOnlyList<RaceToken> tokens)
    {
        var list = new List<RaceToken>();
        tokens = list;
        foreach (var part in values.SelectMany(v => (v ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)))
        {
            if (!TryParse(part, out var token)) return false;
            if (!list.Contains(token)) list.Add(token);
        }
        return true;
    }

    public bool Matches(Race race) => race.Season == Season && (Round is null || race.Round == Round);

    public static string For(Race race, bool namesRound) =>
        namesRound ? $"{race.Season}.{race.Round}" : race.Season.ToString(CultureInfo.InvariantCulture);

    private static bool TryInt(string s, out int value) =>
        int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out value);
}
