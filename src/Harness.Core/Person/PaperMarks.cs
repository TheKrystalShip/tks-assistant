using System.Globalization;
using System.Text.RegularExpressions;

namespace TheKrystalShip.Harness.Person;

/// <summary>
/// What tells one paper from another: the days and the amounts of money its words hold. The same receipt photographed twice is two
/// files, and its days and amounts are the same.
/// </summary>
internal sealed partial record PaperMarks(IReadOnlySet<DateOnly> Days, IReadOnlySet<string> Amounts)
{
    private static readonly string[] Months =
        ["january", "february", "march", "april", "may", "june", "july", "august", "september", "october", "november", "december"];

    /// <summary>Whether two papers share a day and an amount.</summary>
    public bool MayBeTheSame(PaperMarks other) => Days.Overlaps(other.Days) && Amounts.Overlaps(other.Amounts);

    /// <summary>The days and the amounts in <paramref name="text"/>. A day written 03/04/2025 may be either of two, and counts as both.</summary>
    public static PaperMarks Of(string text)
    {
        HashSet<DateOnly> days = [];
        var rest = WithoutDays(text, days);
        return new PaperMarks(days, Amount().Matches(rest).Select(m => Digits(m.Value)).ToHashSet(StringComparer.Ordinal));
    }

    /// <summary><paramref name="text"/> with the days it holds taken out, each added to <paramref name="days"/>.</summary>
    public static string WithoutDays(string text, ISet<DateOnly>? days = null)
    {
        void Add(int year, int month, int day)
        {
            if (year < 100)
                year += 2000;
            if (month is >= 1 and <= 12 && day >= 1 && year is > 1900 and < 2200 && day <= DateTime.DaysInMonth(year, month))
                days?.Add(new DateOnly(year, month, day));
        }

        static int Number(Group group) => int.Parse(group.ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture);
        static int Month(Group group) => Array.FindIndex(Months, m => m.StartsWith(group.Value[..3], StringComparison.OrdinalIgnoreCase)) + 1;

        text = Iso().Replace(text, m =>
        {
            Add(Number(m.Groups[1]), Number(m.Groups[2]), Number(m.Groups[3]));
            return " ";
        });
        text = Slashed().Replace(text, m =>
        {
            Add(Number(m.Groups[3]), Number(m.Groups[2]), Number(m.Groups[1]));
            Add(Number(m.Groups[3]), Number(m.Groups[1]), Number(m.Groups[2]));
            return " ";
        });
        text = DayMonth().Replace(text, m =>
        {
            Add(Number(m.Groups[3]), Month(m.Groups[2]), Number(m.Groups[1]));
            return " ";
        });
        return MonthDay().Replace(text, m =>
        {
            Add(Number(m.Groups[3]), Month(m.Groups[1]), Number(m.Groups[2]));
            return " ";
        });
    }

    /// <summary>
    /// Whether two titles may name one thing: the same words, or every word of the shorter, two at least, in the longer.
    /// </summary>
    public static bool SameThing(string a, string b)
    {
        var (first, second) = (Words(a), Words(b));
        if (first.SetEquals(second))
            return first.Count > 0;
        var (few, many) = first.Count <= second.Count ? (first, second) : (second, first);
        return few.Count >= 2 && few.IsSubsetOf(many);
    }

    private static HashSet<string> Words(string title) =>
        [.. Word().Matches(Accents.Fold(title).ToLowerInvariant()).Select(m => m.Value).Where(w => w is not ("the" or "a" or "an" or "my" or "their" or "of" or "for" or "and"))];

    /// <summary>The letters and digits of <paramref name="text"/> alone, in capitals, as two readings of one value are compared.</summary>
    public static string Plain(string text) => new([.. text.Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant)]);

    private static string Digits(string text) => new([.. text.Where(char.IsAsciiDigit)]);

    [GeneratedRegex(@"\b(\d{4})-(\d{1,2})-(\d{1,2})\b")]
    private static partial Regex Iso();

    [GeneratedRegex(@"\b(\d{1,2})[/.-](\d{1,2})[/.-](\d{4}|\d{2})\b")]
    private static partial Regex Slashed();

    private const string MonthNames = "(jan|feb|mar|apr|may|jun|jul|aug|sep|oct|nov|dec)[a-z]*";

    [GeneratedRegex(@"\b(\d{1,2})(?:st|nd|rd|th)?[\s-]+(?:of\s+)?" + MonthNames + @"\.?,?[\s-]+(\d{4})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DayMonth();

    [GeneratedRegex(@"\b" + MonthNames + @"\.?\s+(\d{1,2})(?:st|nd|rd|th)?,?\s+(\d{4})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MonthDay();

    [GeneratedRegex(@"(?<![\d.,])\d{1,3}(?:[., ]?\d{3})*[.,]\d{2}(?![\d.,]*\d)")]
    private static partial Regex Amount();

    [GeneratedRegex(@"[a-z0-9]+")]
    private static partial Regex Word();
}
