using System.Text.RegularExpressions;

namespace TheKrystalShip.Harness.Monitors;

/// <summary>
/// The days of the week a person names in their words. A model reads "Wednesday" and can count to the
/// wrong date, so the time it writes is held to the day that was said.
/// </summary>
internal static partial class SaidDays
{
    /// <summary>The day of the week <paramref name="word"/> names, or null when it names none.</summary>
    public static DayOfWeek? Of(string word)
    {
        foreach (var day in Enum.GetValues<DayOfWeek>())
            if (word.Equals(day.ToString(), StringComparison.OrdinalIgnoreCase))
                return day;
        return null;
    }

    /// <summary>
    /// The days of the week <paramref name="said"/> names, when they are all it says of the day: empty when it names none, or when it also
    /// says the day another way (tomorrow, in two hours, a date), which the days it names may then not be about.
    /// </summary>
    public static IReadOnlySet<DayOfWeek> In(string? said)
    {
        var text = (said ?? "").ToLowerInvariant();
        return OtherwiseSaid().IsMatch(text)
            ? new HashSet<DayOfWeek>()
            : Word().Matches(text).Select(m => Of(m.Value)).OfType<DayOfWeek>().ToHashSet();
    }

    /// <summary>The first <paramref name="day"/> on which <paramref name="time"/> is still to come in <paramref name="zone"/>.</summary>
    public static DateTimeOffset Next(DayOfWeek day, TimeSpan time, TimeZoneInfo zone, DateTimeOffset now)
    {
        var today = TimeZoneInfo.ConvertTime(now, zone).Date;
        var local = today.AddDays(((int)day - (int)today.DayOfWeek + 7) % 7).Add(time);
        var next = new DateTimeOffset(local, zone.GetUtcOffset(local));
        if (next > now)
            return next;
        local = local.AddDays(7);
        return new DateTimeOffset(local, zone.GetUtcOffset(local));
    }

    [GeneratedRegex(@"\p{L}+")]
    private static partial Regex Word();

    [GeneratedRegex(@"\b(today|tonight|tomorrow|yesterday|(day|days|week|weeks) (before|after|from)|in (a|an|\d+)|\d{4}-\d\d|\d{1,2}[/.]\d{1,2})\b")]
    private static partial Regex OtherwiseSaid();
}
