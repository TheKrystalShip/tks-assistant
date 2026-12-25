using System.Text.RegularExpressions;

using TheKrystalShip.Harness.Person;
using TheKrystalShip.Llm.Files;

namespace TheKrystalShip.Harness.Past;

/// <summary>
/// Which words of a saved line a message holds: how the harness tells the turn that said a thing from the one that only had it saved
/// ("yes, remember that"). A line is the assistant's wording, so words count by how they begin. A long figure or a code is said of one
/// thing alone, so it marks every turn that holds it. A name is said of many, and a small figure of anything: each marks a turn only
/// beside more of the line.
/// </summary>
internal static partial class SaidWords
{
    /// <summary>What a line says of whoever it is about, whatever they said.</summary>
    private static readonly HashSet<string> Wrapping = new(StringComparer.Ordinal)
    {
        "person", "user", "called", "named", "name", "persona", "usuario", "usuaria", "llama", "llamado", "llamada", "nombre", "usuari", "diu", "nom",
    };

    /// <summary>What <paramref name="message"/> does not hold of <paramref name="line"/>.</summary>
    public static Missing Of(string line, string message)
    {
        var words = Words(line);
        var said = new Text(message);
        return new Missing(words, [.. words.Where(w => !said.Holds(w))]);
    }

    /// <summary>What a message does not hold of a line.</summary>
    /// <param name="Line">The words of the line.</param>
    /// <param name="Words">Those the message lacks.</param>
    internal sealed record Missing(IReadOnlyList<Word> Line, IReadOnlyList<Word> Words)
    {
        /// <summary>Whether something of the line was said elsewhere: a figure or a name of it, or most of its words.</summary>
        public bool Unsaid => Words.Any(w => w.Kind != WordKind.Plain) || Words.Count * 2 > Line.Count;

        /// <summary>
        /// Whether the message says too little of the line to have said it itself ("yes, remember that", "remember her name"): a code of it is
        /// missing, or most of the words beside its names and figures.
        /// </summary>
        public bool Bare =>
            Words.Any(w => w.Kind == WordKind.Code) || Words.Count(w => w.Kind == WordKind.Plain) * 2 is var lacks
            && Line.Count(w => w.Kind == WordKind.Plain) is var plain && (plain == 0 || lacks > plain);

        /// <summary>Whether <paramref name="text"/> says a code that is missing.</summary>
        public bool CodeIn(string text) => new Text(text) is var said && Words.Any(w => w.Kind == WordKind.Code && said.Holds(w));

        /// <summary>Whether <paramref name="text"/> says a small figure that is missing, with another word of the line.</summary>
        public bool FigureIn(string text) =>
            new Text(text) is var said && Words.Any(w => w.Kind == WordKind.Figure && said.Holds(w)) && Line.Any(w => w.Kind is WordKind.Plain or WordKind.Name && said.Holds(w));

        /// <summary>
        /// Whether <paramref name="text"/> says most of the names and words that are missing, or half where no name is among them. One that
        /// holds no more of the line than its names says nothing of it, unless the message is as bare.
        /// </summary>
        public bool WordsIn(string text)
        {
            List<Word> missing = [.. Words.Where(w => w.Kind is WordKind.Plain or WordKind.Name)];
            var said = new Text(text);
            var held = missing.Count(said.Holds) * 2;
            var named = missing.Exists(w => w.Kind == WordKind.Name);
            return held > 0 && (named ? held > missing.Count : held >= missing.Count)
                && (Bare || Line.Any(w => w.Kind == WordKind.Plain && said.Holds(w)));
        }
    }

    internal enum WordKind
    {
        Plain,

        /// <summary>Written with a capital inside a sentence.</summary>
        Name,

        /// <summary>One or two digits, with their unit or without: an hour, a size, a number in a list.</summary>
        Figure,

        /// <summary>Three digits or more, or letters and digits together.</summary>
        Code,
    }

    /// <summary>A word, its accents and case folded.</summary>
    internal readonly record struct Word(string Text, WordKind Kind);

    // A text's words, and its digits in one run: a figure written in another grouping ("612 34 56 78") is the same figure.
    private sealed class Text(string text)
    {
        private readonly List<Word> _words = Words(text);
        private readonly string _digits = string.Concat(text.Where(char.IsAsciiDigit));

        public bool Holds(Word word) =>
            _words.Exists(w => w.Text == word.Text || Alike(w.Text, word.Text))
            || word.Text.Length > 2 && word.Text.All(char.IsAsciiDigit) && _digits.Contains(word.Text, StringComparison.Ordinal);
    }

    private static List<Word> Words(string text)
    {
        // A day or a year is how the assistant writes "tomorrow", so it says nothing of who said it.
        var plain = Date().Replace(text, " ");
        var words = new List<Word>();
        foreach (Match match in Run().Matches(plain))
        {
            var word = Ordinal().Replace(Accents.Fold(match.Value), "$1");
            var figure = word.Any(char.IsAsciiDigit);
            if (!figure && (word.Length < 2 || MemoryMatches.FunctionWords.Contains(word) || Wrapping.Contains(word)) || words.Exists(w => w.Text == word))
                continue;
            words.Add(new Word(word,
                figure ? Small().IsMatch(word) ? WordKind.Figure : WordKind.Code
                : char.IsUpper(match.Value[0]) && !Opens(plain, match.Index) ? WordKind.Name : WordKind.Plain));
        }

        return words;
    }

    private static bool Opens(string text, int at)
    {
        while (at > 0 && char.IsWhiteSpace(text[at - 1]) && text[at - 1] != '\n')
            at--;
        return at == 0 || text[at - 1] is '.' or '!' or '?' or ':' or '\n' or '"' or '“' or '¿' or '¡' or '-' or '•';
    }

    // Two forms of one word begin alike: lives and live, vivo and vive.
    private static bool Alike(string a, string b)
    {
        if (a.Any(char.IsAsciiDigit) || b.Any(char.IsAsciiDigit))
            return false;
        var shared = 0;
        while (shared < Math.Min(a.Length, b.Length) && a[shared] == b[shared])
            shared++;
        return shared >= 3 && shared >= Math.Min(a.Length, b.Length) - 1 && Math.Abs(a.Length - b.Length) <= 3;
    }

    [GeneratedRegex(@"[^\W_]+")]
    private static partial Regex Run();

    [GeneratedRegex(@"\b\d{4}-\d{2}-\d{2}\b|\b(?:19|20)\d{2}\b")]
    private static partial Regex Date();

    [GeneratedRegex(@"^(\d+)(?:st|nd|rd|th|o|a)$")]
    private static partial Regex Ordinal();

    [GeneratedRegex(@"^\d{1,2}(?:am|pm|h|min|km|kg|g|l|ml|cl|cm|mm|m)?$")]
    private static partial Regex Small();
}
