using System.Globalization;
using System.Text.RegularExpressions;

using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Monitors;

/// <summary>Reads the times, lengths and patterns a model writes in a monitor.</summary>
internal static class MonitorForms
{
    /// <summary>The shortest interval between the wakes of a time that repeats.</summary>
    public static readonly TimeSpan Shortest = TimeSpan.FromMinutes(5);

    private static readonly Regex Duration = new(
        @"^\s*(\d+)\s*(s|sec|secs|seconds?|m|min|mins|minutes?|h|hr|hrs|hours?|d|days?)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex EveryForm = new(
        @"^every\s+(?<span>.+?)(?:\s+(?:at|from)\s+(?<first>.+))?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex TimeThenDay = new(
        @"^(?<time>\d{1,2}:\d\d)\s+(?:on\s+)?(?<day>\d{4}-\d\d-\d\d|\p{L}+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>When a time comes, read from <c>watch</c>, or why it cannot be; null when it is none of the forms.</summary>
    public sealed record ParsedWhen(string Kind, DateTimeOffset At, int? EverySeconds = null, string? Cron = null, string? Error = null)
    {
        public static ParsedWhen Refused(string error) => new("", default, Error: error);
    }

    // One string for every form: a delay, a local time, an interval with its first time, or a cron.
    public static ParsedWhen? When(string? text, TimeZoneInfo zone, DateTimeOffset now)
    {
        // A model quotes the date it writes, at '2026-12-05 09:00'; no form holds a quote.
        text = string.Join(' ', (text ?? "").Replace("'", "", StringComparison.Ordinal).Replace("\"", "", StringComparison.Ordinal).Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        if (text.Length == 0)
            return null;

        var space = text.IndexOf(' ');
        var (word, rest) = space < 0 ? (text, "") : (text[..space], text[(space + 1)..]);
        switch (word.ToLowerInvariant())
        {
            case "in":
                return SpanOf(rest) is { } delay && delay >= TimeSpan.FromMinutes(1)
                    ? new ParsedWhen(ClockKinds.Once, now + delay)
                    : ParsedWhen.Refused("A delay is a minute or more: 'in 30m', 'in 2h', 'in 1d'.");
            case "at":
                return LocalTime(rest, zone, now) is { } once && once > now
                    ? new ParsedWhen(ClockKinds.Once, once)
                    : ParsedWhen.Refused("at is a local time to come, 'at 2026-12-05 09:00', or a time of day, 'at 08:00'.");
            case "every":
            {
                var form = EveryForm.Match(text);
                if (SpanOf(form.Groups["span"].Value) is not { } interval || interval < Shortest)
                    return ParsedWhen.Refused("An interval is 5 minutes or more: 'every 15m', 'every 1h', 'every 1d'.");
                if (!form.Groups["first"].Success)
                    return new ParsedWhen(ClockKinds.Every, now + interval, (int)interval.TotalSeconds);
                return LocalTime(form.Groups["first"].Value, zone, now) is { } first
                    ? new ParsedWhen(ClockKinds.Every, first, (int)interval.TotalSeconds)
                    : ParsedWhen.Refused("The first time is a local time, 'every 1d at 2026-12-05 08:00', or a time of day, 'every 1d at 08:00'.");
            }
        }

        if (CronExpression.Parse(text) is not { } parsed)
            return null;
        if (parsed.Next(now, zone) is not { } next || parsed.Next(next, zone) is not { } after)
            return ParsedWhen.Refused("That cron names no time to come.");
        return after - next < Shortest
            ? ParsedWhen.Refused("A cron fires at most every 5 minutes.")
            : new ParsedWhen(ClockKinds.Cron, now, Cron: text);
    }

    public static bool ValidPattern(string pattern)
    {
        try
        {
            _ = new Regex(pattern, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }


    // A delay or interval: '30m', '2 hours', '1d'.
    public static TimeSpan? SpanOf(string? text)
    {
        var m = Duration.Match(text ?? "");
        if (!m.Success || !int.TryParse(m.Groups[1].Value, out var n))
            return null;
        return char.ToLowerInvariant(m.Groups[2].Value[0]) switch
        {
            's' => TimeSpan.FromSeconds(n),
            'm' => TimeSpan.FromMinutes(n),
            'h' => TimeSpan.FromHours(n),
            _ => TimeSpan.FromDays(n),
        };
    }

    // A local time in the person's zone: a full one, or a time of day, the next one to come.
    private static DateTimeOffset? LocalTime(string text, TimeZoneInfo zone, DateTimeOffset now)
    {
        text = text.Trim();
        // The time and then the day, '18:00 on 2026-12-05' or '18:00 wednesday': the same two, the day first.
        if (TimeThenDay.Match(text) is { Success: true } turned)
            text = $"{turned.Groups["day"].Value} {turned.Groups["time"].Value}";
        if (text.Split(' ', 2) is [var word, var clock] && SaidDays.Of(word) is { } weekday
            && TimeOnly.TryParseExact(clock, ["HH:mm", "H:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var hour))
            return SaidDays.Next(weekday, hour.ToTimeSpan(), zone, now);
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var stamped)
            && (text.EndsWith('Z') || text.Contains('+') || text.LastIndexOf('-') > 9))
            return stamped;
        if (DateTime.TryParseExact(text, ["yyyy-MM-ddTHH:mm", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-dd HH:mm", "yyyy-MM-dd HH:mm:ss"],
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
            return new DateTimeOffset(local, zone.GetUtcOffset(local));
        if (TimeOnly.TryParseExact(text, ["HH:mm", "H:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
        {
            var today = TimeZoneInfo.ConvertTime(now, zone).Date.Add(time.ToTimeSpan());
            var candidate = new DateTimeOffset(today, zone.GetUtcOffset(today));
            if (candidate <= now)
            {
                var tomorrow = today.AddDays(1);
                candidate = new DateTimeOffset(tomorrow, zone.GetUtcOffset(tomorrow));
            }

            return candidate;
        }

        return null;
    }
}
