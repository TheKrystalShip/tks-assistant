using System.Globalization;
using System.Text;

namespace TheKrystalShip.Harness.Voice;

/// <summary>
/// Speech as the matcher reads it: lowercase words with the accents and punctuation folded away, digits kept as the
/// recogniser writes them, and numbers read as digits or as words.
/// </summary>
internal static class VoiceText
{
    /// <summary>The most words one number is written in.</summary>
    public const int MaxNumberWords = 6;

    /// <summary>
    /// The words of <paramref name="text"/>. Apostrophes are dropped, so "don't" and "dont" are one word; any other mark
    /// separates words, except the point or comma between digits, which makes one decimal number ("2,5" reads as "2.5").
    /// </summary>
    public static List<string> Words(string? text)
    {
        var words = new List<string>();
        if (string.IsNullOrEmpty(text))
            return words;

        var current = new StringBuilder();
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsLetterOrDigit(c))
            {
                current.Append(Fold(c));
            }
            else if (c is '\'' or '’')
            {
                continue;
            }
            else if (c is '.' or ',' && current.Length > 0 && char.IsDigit(current[^1]) && i + 1 < text.Length && char.IsDigit(text[i + 1]))
            {
                current.Append('.');
            }
            else if (current.Length > 0)
            {
                words.Add(current.ToString());
                current.Clear();
            }
        }

        if (current.Length > 0)
            words.Add(current.ToString());
        return words;
    }

    /// <summary>The words of <paramref name="text"/> as one string, for a comparison of whole utterances.</summary>
    public static string Folded(string? text) => string.Join(' ', Words(text));

    /// <summary>
    /// Whether <paramref name="text"/> holds nothing a person said: it is empty, has no letter or digit, or is only what a
    /// recogniser writes for a quiet room (<c>[BLANK_AUDIO]</c>, <c>(silence)</c>).
    /// </summary>
    public static bool IsBlank(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return true;

        var trimmed = text.Trim();
        var bracketed = (trimmed[0] == '[' && trimmed[^1] == ']') || (trimmed[0] == '(' && trimmed[^1] == ')');
        return bracketed || Words(trimmed).Count == 0;
    }

    private static char Fold(char c) => Accents.Fold(c);

    // ---- numbers ------------------------------------------------------------------------------

    private enum Word { Zero, Unit, Teen, Tens, Hundred }

    private static readonly Dictionary<string, (Word Kind, int Value)> Numbers = Build();

    private static readonly HashSet<string> Joiners = ["and"];

    private static Dictionary<string, (Word, int)> Build()
    {
        var map = new Dictionary<string, (Word, int)>(StringComparer.Ordinal);
        void Add(Word kind, int first, int step, params string[] names)
        {
            for (var i = 0; i < names.Length; i++)
                map[names[i]] = (kind, first + (step * i));
        }

        Add(Word.Zero, 0, 1, "zero");
        Add(Word.Unit, 1, 1, "one", "two", "three", "four", "five", "six", "seven", "eight", "nine");
        Add(Word.Teen, 10, 1, "ten", "eleven", "twelve", "thirteen", "fourteen", "fifteen", "sixteen", "seventeen", "eighteen", "nineteen");
        Add(Word.Tens, 20, 10, "twenty", "thirty", "forty", "fifty", "sixty", "seventy", "eighty", "ninety");
        Add(Word.Hundred, 100, 1, "hundred");
        return map;
    }

    /// <summary>
    /// The number the <paramref name="count"/> words from <paramref name="start"/> are, as digits ("5", "2.5") or as number
    /// words ("twenty five"); null when they are not exactly one number.
    /// </summary>
    public static double? Number(IReadOnlyList<string> words, int start, int count)
    {
        if (count < 1 || start < 0 || start + count > words.Count)
            return null;

        if (count == 1 && words[start].Length > 0 && char.IsDigit(words[start][0]))
            return double.TryParse(words[start], NumberStyles.Float, CultureInfo.InvariantCulture, out var digits) ? digits : null;

        double total = 0, current = 0;
        Word? last = null;
        var counted = 0;
        for (var i = start; i < start + count; i++)
        {
            var word = words[i];
            if (Joiners.Contains(word) && i > start && i < start + count - 1)
                continue;
            if (!Numbers.TryGetValue(word, out var entry))
                return null;

            var (kind, value) = entry;
            counted++;
            switch (kind)
            {
                case Word.Zero:
                    if (count != 1)
                        return null;
                    break;
                case Word.Unit when last is Word.Unit or Word.Teen:
                case Word.Teen when last is Word.Unit or Word.Teen or Word.Tens:
                case Word.Tens when last is Word.Unit or Word.Teen or Word.Tens or Word.Zero:
                    return null;
                case Word.Hundred:
                    current = (current == 0 ? 1 : current) * 100;
                    break;
                default:
                    current += value;
                    break;
            }

            last = kind;
        }

        total += current;
        return counted == 0 ? null : total;
    }
}
