using System.Globalization;

using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Schedules;

/// <summary>When a schedule is due, and how a person reads when it fires.</summary>
public static class ScheduleTimes
{
    /// <summary>How late a due time may be handled and still count as on time; later it is <c>missed</c>.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(2);

    /// <summary>
    /// The time a schedule is next due, or null when it is over: removed, a once that fired, an <c>until</c> that
    /// matched, or a cron that names no time ahead.
    /// </summary>
    public static DateTimeOffset? NextDue(ScheduleState state)
    {
        if (state.RemovedAt is not null || state.Runs.Any(r => r.Outcome == ScheduleOutcomes.Ended))
            return null;

        var spec = state.Spec;
        // A suspended run spent nothing: the time it stood for is still due.
        var spent = state.Runs.Where(r => r.Outcome != ScheduleOutcomes.Suspended).ToList();
        var last = spent.Count > 0 ? spent.Max(r => r.Due) : (DateTimeOffset?)null;
        switch (spec.Kind)
        {
            case ScheduleKinds.Once:
                return last is null ? spec.At : null;
            case ScheduleKinds.Every when spec.EverySeconds is > 0 and var seconds:
                return last is { } previous ? previous.AddSeconds(seconds) : spec.At;
            case ScheduleKinds.Cron when CronExpression.Parse(spec.Cron) is { } cron:
                return cron.Next(last ?? spec.CreatedAt, ZoneOf(spec));
            default:
                return null;
        }
    }

    /// <summary>
    /// The due time a late fire stands for: the latest of the schedule's times at or before <paramref name="now"/>, so
    /// times missed while nothing could fire it collapse into one wake.
    /// </summary>
    public static DateTimeOffset Latest(ScheduleSpec spec, DateTimeOffset due, DateTimeOffset now)
    {
        switch (spec.Kind)
        {
            case ScheduleKinds.Every when spec.EverySeconds is > 0 and var seconds:
                var steps = Math.Max(0, (long)Math.Floor((now - due).TotalSeconds / seconds));
                return due.AddSeconds(steps * seconds);
            case ScheduleKinds.Cron when CronExpression.Parse(spec.Cron) is { } cron:
                var latest = due;
                for (var i = 0; i < 100_000 && cron.Next(latest, ZoneOf(spec)) is { } next && next <= now; i++)
                    latest = next;
                return latest;
            default:
                return due;
        }
    }

    /// <summary>The zone a schedule's times of day are read in; the host's when its own is unknown here.</summary>
    public static TimeZoneInfo ZoneOf(ScheduleSpec spec) =>
        TimeZoneInfo.TryFindSystemTimeZoneById(spec.Zone, out var zone) ? zone : TimeZoneInfo.Local;

    /// <summary>When a schedule fires, as a person reads it, in its zone: a cron is said in words, never shown as one.</summary>
    public static string Words(ScheduleSpec spec)
    {
        var zone = ZoneOf(spec);
        switch (spec.Kind)
        {
            case ScheduleKinds.Once:
                return "Once, " + Moment(TimeZoneInfo.ConvertTime(spec.At, zone));
            case ScheduleKinds.Every when spec.EverySeconds is { } seconds:
                return "Every " + Span(TimeSpan.FromSeconds(seconds))
                    + (spec.At > spec.CreatedAt.AddMinutes(1) ? ", from " + Moment(TimeZoneInfo.ConvertTime(spec.At, zone)) : "");
            case ScheduleKinds.Cron:
                return CronWords(spec.Cron ?? "");
            default:
                return "";
        }
    }

    private static string Moment(DateTimeOffset local) =>
        local.ToString("ddd d MMM, h:mm tt", CultureInfo.InvariantCulture);

    /// <summary>A span in the largest whole unit that states it: <c>15 minutes</c>, <c>2 hours</c>, <c>day</c>.</summary>
    public static string Span(TimeSpan span)
    {
        static string Of(double n, string unit) => n == 1 ? unit : $"{n.ToString(CultureInfo.InvariantCulture)} {unit}s";
        return span.TotalDays >= 1 && span.TotalDays % 1 == 0 ? Of(span.TotalDays, "day")
            : span.TotalHours >= 1 && span.TotalHours % 1 == 0 ? Of(span.TotalHours, "hour")
            : Of(Math.Round(span.TotalMinutes), "minute");
    }

    /// <summary>A span as a length: <c>1 hour</c>, <c>15 minutes</c>.</summary>
    public static string Length(TimeSpan span) => Span(span) is var words && char.IsAsciiDigit(words[0]) ? words : "1 " + words;

    private static readonly string[] Weekdays = ["Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday"];

    // The common crons in words; any other is said as times the person set.
    private static string CronWords(string cron)
    {
        var f = cron.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (f.Length != 5)
            return "At times set by a pattern";
        var (minute, hour, day, month, weekday) = (f[0], f[1], f[2], f[3], f[4]);
        var fixedMinute = int.TryParse(minute, out var m);
        var fixedHour = int.TryParse(hour, out var h);
        var at = fixedMinute && fixedHour ? new DateTime(2000, 1, 1, h, m, 0).ToString("h:mm tt", CultureInfo.InvariantCulture) : null;

        if (month == "*" && day == "*")
        {
            if (at is not null)
                return weekday switch
                {
                    "*" => $"Every day at {at}",
                    "1-5" => $"Weekdays at {at}",
                    "0,6" or "6,0" or "6-7" => $"Weekends at {at}",
                    _ when int.TryParse(weekday, out var d) && d is >= 0 and <= 7 => $"Every {Weekdays[d]} at {at}",
                    _ => $"At {at} on some days of the week",
                };
            if (weekday == "*" && hour == "*" && fixedMinute)
                return m == 0 ? "Every hour, on the hour" : $"Every hour at :{m:00}";
            if (weekday == "*" && hour == "*" && minute.StartsWith("*/", StringComparison.Ordinal)
                && int.TryParse(minute[2..], out var every))
                return $"Every {Span(TimeSpan.FromMinutes(every))}";
            if (weekday == "*" && fixedMinute && hour.StartsWith("*/", StringComparison.Ordinal)
                && int.TryParse(hour[2..], out var hours))
                return $"Every {Span(TimeSpan.FromHours(hours))}" + (m == 0 ? "" : $" at :{m:00}");
        }

        if (month == "*" && weekday == "*" && at is not null && int.TryParse(day, out var date))
            return $"Monthly on day {date} at {at}";
        return "At times set by a pattern";
    }
}
