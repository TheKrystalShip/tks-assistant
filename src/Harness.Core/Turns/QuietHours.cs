using System.Globalization;

namespace TheKrystalShip.Harness.Turns;

/// <summary>
/// The person's quiet hours, the <c>quiet-hours</c> field of their profile (<c>HH:mm-HH:mm</c>, which may run past midnight):
/// what a run nobody started tells them waits until they end.
/// </summary>
public static class QuietHours
{
    /// <summary>The key of the field among the base person fields.</summary>
    public const string Field = "quiet-hours";

    /// <summary>
    /// When the quiet hours <paramref name="value"/> names end, in <paramref name="zone"/>, when <paramref name="now"/> falls
    /// inside them; null when it does not, or the field holds nothing it can read.
    /// </summary>
    public static DateTimeOffset? EndAfter(string? value, TimeZoneInfo zone, DateTimeOffset now)
    {
        if (value?.Split('-') is not [var from, var to]
            || !TimeOnly.TryParseExact(from.Trim(), ["HH:mm", "H:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var start)
            || !TimeOnly.TryParseExact(to.Trim(), ["HH:mm", "H:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var end)
            || start == end)
            return null;

        var local = TimeZoneInfo.ConvertTime(now, zone);
        var time = TimeOnly.FromDateTime(local.DateTime);
        var spansMidnight = start > end;
        var inside = spansMidnight ? time >= start || time < end : time >= start && time < end;
        if (!inside)
            return null;

        // After the hours' end: today's, unless they began before midnight and it is still that evening.
        var day = spansMidnight && time >= start ? local.Date.AddDays(1) : local.Date;
        var at = day.Add(end.ToTimeSpan());
        return new DateTimeOffset(at, zone.GetUtcOffset(at));
    }
}
