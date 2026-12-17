using System.Globalization;

namespace F1Compare.Core;

public static class LapTime
{
    /// <summary>Parses "1:23.226", "38.875", "21:34.5" or "2:51:17.400" into milliseconds.</summary>
    public static int? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        decimal seconds = 0;
        foreach (var part in text.Trim().TrimStart('+').Split(':'))
        {
            if (!decimal.TryParse(part, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value)) return null;
            seconds = seconds * 60 + value;
        }
        return (int)Math.Round(seconds * 1000);
    }

    /// <summary>83226 becomes "1:23.226"; hours are added when needed.</summary>
    public static string Format(long ms)
    {
        var t = TimeSpan.FromMilliseconds(ms);
        return t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss\.fff", CultureInfo.InvariantCulture)
            : t.TotalMinutes >= 1 ? t.ToString(@"m\:ss\.fff", CultureInfo.InvariantCulture)
            : t.ToString(@"s\.fff", CultureInfo.InvariantCulture);
    }

    /// <summary>2664 becomes "+2.664".</summary>
    public static string FormatGap(long ms) => (ms < 0 ? "−" : "+") + Format(Math.Abs(ms));
}
