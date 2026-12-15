using System.Globalization;
using System.Text;

namespace TheKrystalShip.Harness.Voice;

/// <summary>
/// Speech as the matcher reads it: lowercase words with the accents and punctuation folded away, digits kept as the
/// recogniser writes them, and numbers read as digits or as words in English, Spanish and Catalan.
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

    private static char Fold(char c)
    {
        c = char.ToLowerInvariant(c);
        return c switch
        {
            'á' or 'à' or 'ä' or 'â' or 'ã' => 'a',
            'é' or 'è' or 'ë' or 'ê' => 'e',
            'í' or 'ì' or 'ï' or 'î' => 'i',
            'ó' or 'ò' or 'ö' or 'ô' or 'õ' => 'o',
            'ú' or 'ù' or 'ü' or 'û' => 'u',
            'ñ' => 'n',
            'ç' => 'c',
            _ => c,
        };
    }

    // ---- numbers ------------------------------------------------------------------------------

    private enum Word { Zero, Unit, Teen, Tens, Hundred }

    private static readonly Dictionary<string, (Word Kind, int Value)> Numbers = Build();

    private static readonly HashSet<string> Joiners = ["and", "y", "i"];

    private static Dictionary<string, (Word, int)> Build()
    {
        var map = new Dictionary<string, (Word, int)>(StringComparer.Ordinal);
        void Add(Word kind, int first, params string[] names)
        {
            for (var i = 0; i < names.Length; i++)
                if (names[i].Length > 0)
                    map[names[i]] = (kind, first + i);
        }

        Add(Word.Zero, 0, "zero", "cero");
        Add(Word.Unit, 1, "one", "two", "three", "four", "five", "six", "seven", "eight", "nine");
        Add(Word.Unit, 1, "uno", "dos", "tres", "cuatro", "cinco", "seis", "siete", "ocho", "nueve");
        Add(Word.Unit, 1, "un", "dues", "", "quatre", "cinc", "sis", "set", "vuit", "nou");
        map["u"] = (Word.Unit, 1);
        map["una"] = (Word.Unit, 1);
        Add(Word.Teen, 10, "ten", "eleven", "twelve", "thirteen", "fourteen", "fifteen", "sixteen", "seventeen", "eighteen", "nineteen");
        Add(Word.Teen, 10, "diez", "once", "doce", "trece", "catorce", "quince", "dieciseis", "diecisiete", "dieciocho", "diecinueve");
        Add(Word.Teen, 10, "deu", "onze", "dotze", "tretze", "catorze", "quinze", "setze", "disset", "divuit", "dinou");
        map["twenty"] = (Word.Tens, 20);
        map["veinte"] = (Word.Tens, 20);
        map["vint"] = (Word.Tens, 20);
        void AddTens(params string[] names)
        {
            for (var i = 0; i < names.Length; i++)
                map[names[i]] = (Word.Tens, 30 + 10 * i);
        }

        AddTens("thirty", "forty", "fifty", "sixty", "seventy", "eighty", "ninety");
        AddTens("treinta", "cuarenta", "cincuenta", "sesenta", "setenta", "ochenta", "noventa");
        AddTens("trenta", "quaranta", "cinquanta", "seixanta", "setanta", "vuitanta", "noranta");
        // Spanish writes 21 to 29 as one word.
        string[] twenties = ["veintiuno", "veintidos", "veintitres", "veinticuatro", "veinticinco", "veintiseis", "veintisiete", "veintiocho", "veintinueve"];
        for (var i = 0; i < twenties.Length; i++)
            map[twenties[i]] = (Word.Teen, 21 + i);
        map["veintiun"] = (Word.Teen, 21);
        map["hundred"] = (Word.Hundred, 100);
        map["cien"] = (Word.Hundred, 100);
        map["ciento"] = (Word.Hundred, 100);
        map["cent"] = (Word.Hundred, 100);
        return map;
    }

    /// <summary>
    /// The number the <paramref name="count"/> words from <paramref name="start"/> are, as digits ("5", "2.5") or as number
    /// words ("twenty five", "treinta y cinco"); null when they are not exactly one number.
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
                case Word.Hundred when word == "hundred":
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
