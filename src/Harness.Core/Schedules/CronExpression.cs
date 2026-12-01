namespace TheKrystalShip.Harness.Schedules;

/// <summary>
/// A five-field cron (minute, hour, day of month, month, day of week), as OpenCode's schedules and every cron read it:
/// each field is <c>*</c>, a number, a range <c>a-b</c>, a step <c>*/n</c> or <c>a-b/n</c>, or a list of those; day
/// of week 0 and 7 are Sunday. When both day fields are restricted, a day matching either is due.
/// </summary>
public sealed class CronExpression
{
    private readonly bool[] _minutes = new bool[60];
    private readonly bool[] _hours = new bool[24];
    private readonly bool[] _days = new bool[32];
    private readonly bool[] _months = new bool[13];
    private readonly bool[] _weekdays = new bool[7];
    private readonly bool _anyDay;
    private readonly bool _anyWeekday;

    private CronExpression(string[] fields)
    {
        Fill(fields[0], _minutes, 0, 59);
        Fill(fields[1], _hours, 0, 23);
        Fill(fields[2], _days, 1, 31);
        Fill(fields[3], _months, 1, 12);
        var weekdays = new bool[8];
        Fill(fields[4], weekdays, 0, 7);
        for (var d = 0; d < 7; d++)
            _weekdays[d] = weekdays[d] || (d == 0 && weekdays[7]);
        _anyDay = fields[2] == "*";
        _anyWeekday = fields[4] == "*";
    }

    /// <summary>Reads <paramref name="text"/>; null when it is not a five-field cron.</summary>
    public static CronExpression? Parse(string? text)
    {
        var fields = (text ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length != 5)
            return null;
        try
        {
            return new CronExpression(fields);
        }
        catch (Exception ex) when (ex is FormatException or OverflowException)
        {
            return null;
        }
    }

    /// <summary>The first minute after <paramref name="after"/> the cron names, read in <paramref name="zone"/>; null within four years.</summary>
    public DateTimeOffset? Next(DateTimeOffset after, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(after, zone).DateTime;
        var t = new DateTime(local.Year, local.Month, local.Day, local.Hour, local.Minute, 0, DateTimeKind.Unspecified).AddMinutes(1);
        var limit = t.AddYears(4);
        while (t < limit)
        {
            if (!_months[t.Month])
            {
                t = new DateTime(t.Year, t.Month, 1, 0, 0, 0).AddMonths(1);
                continue;
            }

            if (!DayMatches(t))
            {
                t = t.Date.AddDays(1);
                continue;
            }

            if (!_hours[t.Hour])
            {
                t = t.Date.AddHours(t.Hour + 1);
                continue;
            }

            if (!_minutes[t.Minute])
            {
                t = t.AddMinutes(1);
                continue;
            }

            // A local time the clocks skip does not exist; the next one that does is due instead.
            if (zone.IsInvalidTime(t))
            {
                t = t.AddMinutes(1);
                continue;
            }

            return new DateTimeOffset(t, zone.GetUtcOffset(t));
        }

        return null;
    }

    private bool DayMatches(DateTime t)
    {
        var day = _days[t.Day];
        var weekday = _weekdays[(int)t.DayOfWeek];
        return _anyDay && _anyWeekday ? true
            : _anyDay ? weekday
            : _anyWeekday ? day
            : day || weekday;
    }

    private static void Fill(string field, bool[] into, int min, int max)
    {
        foreach (var part in field.Split(','))
        {
            var step = 1;
            var range = part;
            var slash = part.IndexOf('/');
            if (slash >= 0)
            {
                step = int.Parse(part[(slash + 1)..]);
                range = part[..slash];
                if (step < 1)
                    throw new FormatException();
            }

            int from, to;
            if (range == "*")
            {
                (from, to) = (min, max);
            }
            else if (range.IndexOf('-') is var dash and > 0)
            {
                from = int.Parse(range[..dash]);
                to = int.Parse(range[(dash + 1)..]);
            }
            else
            {
                from = int.Parse(range);
                to = slash >= 0 ? max : from;
            }

            if (from < min || to > max || from > to)
                throw new FormatException();
            for (var v = from; v <= to; v += step)
                into[v] = true;
        }
    }
}
