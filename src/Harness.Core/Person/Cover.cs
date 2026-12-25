using System.Globalization;
using System.Text.RegularExpressions;

namespace TheKrystalShip.Harness.Person;

/// <summary>
/// The last day something is covered: a day as it stands, or a length counted from one ("3 years after 2025-03-14"), which is
/// counted here because a small model counts dates wrong.
/// </summary>
/// <param name="Until">The last day.</param>
/// <param name="Counted">How it was counted, for a length; null for a day given as it stands.</param>
internal sealed partial record Cover(DateOnly Until, string? Counted)
{
    /// <summary>Reads what the model wrote; null when it is neither form.</summary>
    public static Cover? Read(string text)
    {
        text = text.Trim().TrimEnd('.');
        if (DayOf(text) is { } day)
            return new Cover(day, null);
        if (Length().Match(text) is not { Success: true } length || DayOf(length.Groups["from"].Value) is not { } from
            || !int.TryParse(length.Groups["count"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var count) || count is 0 or > 1200)
            return null;

        var unit = length.Groups["unit"].Value.ToLowerInvariant();
        var until = unit switch
        {
            "year" => from.AddYears(count),
            "month" => from.AddMonths(count),
            "week" => from.AddDays(7 * count),
            _ => from.AddDays(count),
        };
        return new Cover(until, $"{count} {unit}{(count == 1 ? "" : "s")} after {from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}");
    }

    private static DateOnly? DayOf(string text) =>
        DateOnly.TryParseExact(text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null;

    [GeneratedRegex(@"^(?<count>\d{1,4})[\s-]*(?<unit>year|month|week|day)s?\s+(?:after|from)\s+(?<from>\S+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Length();
}
