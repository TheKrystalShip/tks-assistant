using System.Text.RegularExpressions;

using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Person;

/// <summary>
/// A value one reading of a picture gave and the transcription does not hold. A model that cannot make out a number reads it as a
/// believable one, with nothing to say so, but reads it otherwise when it is asked for that number itself.
/// </summary>
/// <param name="What">What the value is, as the model was asked for it; "text" for one the assistant's own words hold.</param>
/// <param name="Value">The value as it was read.</param>
internal sealed partial record Doubt(string What, string Value)
{
    /// <summary>How the line that says the doubts starts.</summary>
    public const string Lead = "UNSURE";

    /// <summary>What stands beside a number that is in doubt: a caveat under a page is not read by who takes the number from the top of it.</summary>
    public const string Mark = "[UNSURE]";

    private const string InWords = "text";

    /// <summary>The longest a value is: past it, it is a line of the paper and not a number.</summary>
    private const int MaxLength = 40;

    /// <summary>
    /// What the picture is asked for, a line for each. Measured on 49 receipts and motor labels: the hard labels answer otherwise in most
    /// of three askings, and a clear receipt hardly ever does.
    /// </summary>
    public const string Request =
        "Copy these from the picture, each exactly as it is written there, one to a line under the name given here:\n"
        + "Model: the model or type number\nSerial: the serial number\nDate: the date of the purchase, or of manufacture\nTotal: the total paid\n"
        + "Leave out a line for what the picture does not write or what cannot be read. Never guess.";

    private static readonly string[] Names = ["Model", "Serial", "Date", "Total"];

    /// <summary>The values of an <paramref name="answer"/> to <see cref="Request"/> that <paramref name="reading"/> does not hold.</summary>
    public static IEnumerable<Doubt> In(string answer, string reading)
    {
        var held = PaperMarks.Plain(reading);
        var days = PaperMarks.Of(reading).Days;
        foreach (var line in answer.Split('\n'))
        {
            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon < 0 || Names.FirstOrDefault(n => string.Equals(n, line[..colon].Trim(' ', '-', '*'), StringComparison.OrdinalIgnoreCase)) is not { } name)
                continue;
            var value = line[(colon + 1)..].Trim(' ', '*', '\r', '.');
            if (value.Length <= MaxLength && value.Any(char.IsAsciiDigit) && !Holds(held, days, value))
                yield return new Doubt(name.ToLowerInvariant(), value);
        }
    }

    /// <summary>
    /// The numbers of four characters or more in the assistant's own <paramref name="words"/> that <paramref name="reading"/> does not
    /// hold. A day is left out: the words write it their own way.
    /// </summary>
    public static IEnumerable<Doubt> Between(string words, string reading)
    {
        var held = PaperMarks.Plain(reading);
        foreach (Match token in Token().Matches(PaperMarks.WithoutDays(words)))
        {
            var plain = PaperMarks.Plain(token.Value);
            if (plain.Length is >= 4 and <= MaxLength && plain.Any(char.IsAsciiDigit) && !held.Contains(plain, StringComparison.Ordinal))
                yield return new Doubt(InWords, token.Value.Trim('.', ',', '-', '/'));
        }
    }

    /// <summary><paramref name="words"/> with <see cref="Mark"/> beside each number of theirs that is in doubt.</summary>
    public static string Marked(string words, IReadOnlyList<Doubt> doubts)
    {
        foreach (var value in doubts.Where(d => d.What == InWords).Select(d => d.Value).Distinct(StringComparer.Ordinal))
            words = Regex.Replace(words, $@"(?<![\p{{L}}\d]){Regex.Escape(value)}(?![\p{{L}}\d])(?! {Regex.Escape(Mark)})", m => $"{m.Value} {Mark}");
        return words;
    }

    /// <summary>
    /// The line a page says its doubts in; null when there are none. A value the picture gave twice is written; one it gave once is not,
    /// only that it reads another way each time: a model that is asked for the number takes the one that is written.
    /// </summary>
    public static string? Line(IReadOnlyList<Doubt> doubts)
    {
        if (doubts.Count == 0)
            return null;
        List<string> said = [];
        foreach (var what in doubts.Where(d => d.What != InWords).GroupBy(d => d.What))
        {
            // The digits of a sum decide whether it is the same one: a currency beside it does not.
            var given = what.GroupBy(d => PaperMarks.Plain(d.Value).TrimStart([.. "ABCDEFGHIJKLMNOPQRSTUVWXYZ"])).Where(v => v.Count() > 1).Select(v => v.First().Value).ToList();
            said.Add(given.Count > 0 ? $"read again, its {what.Key} is \"{string.Join("\" or \"", given)}\"" : $"its {what.Key} reads another way each time");
        }

        if (doubts.Where(d => d.What == InWords).Select(d => d.Value).Distinct(StringComparer.Ordinal).ToList() is { Count: > 0 } words)
            said.Add($"it does not show {string.Join(", ", words.Select(w => $"\"{w}\""))}, which the words kept with it say");
        return $"{Lead}: this picture is hard to read; {string.Join("; ", said)}. Look at it before relying on a number from it.";
    }

    private static bool Holds(string held, IReadOnlySet<DateOnly> days, string value) =>
        held.Contains(PaperMarks.Plain(value), StringComparison.Ordinal)
        || (PaperMarks.Of(value).Days is { Count: > 0 } day && days.Overlaps(day));

    // A run of letters, digits and what stands inside a number, with a digit in it.
    [GeneratedRegex(@"[\p{L}\d][\p{L}\d./,-]*")]
    private static partial Regex Token();
}
