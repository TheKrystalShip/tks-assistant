using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace TheKrystalShip.Harness.Monitors;

/// <summary>
/// The days of the week a person names in their words, in English, Spanish and Catalan. A model reads "Wednesday" and can count to the
/// wrong date, so the time it writes is held to the day that was said.
/// </summary>
internal static partial class SaidDays
{
    private static readonly string[][] Names =
    [
        ["sunday", "domingo", "diumenge"],
        ["monday", "lunes", "dilluns"],
        ["tuesday", "martes", "dimarts"],
        ["wednesday", "miercoles", "dimecres"],
        ["thursday", "jueves", "dijous"],
        ["friday", "viernes", "divendres"],
        ["saturday", "sabado", "dissabte"],
    ];

    /// <summary>The day of the week <paramref name="word"/> names, or null when it names none.</summary>
    public static DayOfWeek? Of(string word)
    {
        var folded = Folded(word);
        for (var day = 0; day < Names.Length; day++)
            if (Names[day].Contains(folded))
                return (DayOfWeek)day;
        return null;
    }

    /// <summary>
    /// The days of the week <paramref name="said"/> names, when they are all it says of the day: empty when it names none, or when it also
    /// says the day another way (tomorrow, in two hours, a date), which the days it names may then not be about.
    /// </summary>
    public static IReadOnlySet<DayOfWeek> In(string? said)
    {
        var text = InTheMorning().Replace(Folded(said ?? ""), " ");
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

    // Lower case and with no accents, as people also write the days.
    private static string Folded(string text) =>
        string.Concat(text.Normalize(NormalizationForm.FormD).Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)).ToLowerInvariant();

    [GeneratedRegex(@"\p{L}+")]
    private static partial Regex Word();

    // "mañana" is the morning here, and tomorrow anywhere else.
    [GeneratedRegex(@"\b(por|de|en|a) la manana\b")]
    private static partial Regex InTheMorning();

    [GeneratedRegex(@"\b(today|tonight|tomorrow|yesterday|hoy|manana|ayer|avui|dema|ahir|(day|days|week|weeks) (before|after|from)|(dia|dies|dias|semana|setmana) (antes|abans|despues|despres)|(in|en|dentro de|d['’]aqui a) (a|an|un|una|\d+)|\d{4}-\d\d|\d{1,2}[/.]\d{1,2}|\d{1,2} (de|d['’]) ?\p{L}+)\b")]
    private static partial Regex OtherwiseSaid();
}
