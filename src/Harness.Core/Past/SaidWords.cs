using System.Text.RegularExpressions;

using TheKrystalShip.Harness.Person;
using TheKrystalShip.Llm.Files;

namespace TheKrystalShip.Harness.Past;

/// <summary>
/// Which words of a saved line a message holds: how the harness tells the turn that said a thing from the one that only had it saved
/// ("yes, remember that"). A line is the assistant's wording, so words count by how they begin; what a line is kept for is mostly a figure
/// or a name, so one of those missing says more than the rest.
/// </summary>
internal static partial class SaidWords
{
    /// <summary>What a line says of whoever it is about, whatever they said.</summary>
    private static readonly HashSet<string> Wrapping = new(StringComparer.Ordinal)
    {
        "person", "user", "called", "named", "name", "persona", "usuario", "usuaria", "llama", "llamado", "llamada", "nombre", "usuari", "diu", "nom",
    };

    /// <summary>The words of <paramref name="line"/> that <paramref name="message"/> does not hold.</summary>
    public static Missing Of(string line, string message)
    {
        var words = Words(line);
        var said = Words(message);
        var figures = Digits(message);
        List<Word> missing = [.. words.Where(w => !Holds(said, figures, w))];
        return new Missing(missing, words.Count);
    }

    /// <summary>The words of a line a message does not hold.</summary>
    /// <param name="Words">Those words.</param>
    /// <param name="Of">How many words the line has.</param>
    internal sealed record Missing(IReadOnlyList<Word> Words, int Of)
    {
        /// <summary>Whether the message cannot be what said the line: a figure or a name of it is missing, or most of its words.</summary>
        public bool Unsaid => Words.Any(w => w.Telling) || Words.Count * 2 > Of;

        /// <summary>Whether <paramref name="text"/> says what is missing: one of its figures or names, or half of its words when it has neither.</summary>
        public bool SaidBy(string text)
        {
            var said = SaidWords.Words(text);
            var figures = Digits(text);
            return Words.Any(w => w.Telling)
                ? Words.Any(w => w.Telling && Holds(said, figures, w))
                : Words.Count > 0 && Words.Count(w => Holds(said, figures, w)) * 2 >= Words.Count;
        }
    }

    /// <summary>A word, its accents and case folded.</summary>
    /// <param name="Text">The word.</param>
    /// <param name="Telling">Whether it is a figure, or a name: written with a capital inside a sentence.</param>
    internal readonly record struct Word(string Text, bool Telling);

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
            words.Add(new Word(word, figure || char.IsUpper(match.Value[0]) && !Opens(plain, match.Index)));
        }

        return words;
    }

    private static bool Opens(string text, int at)
    {
        while (at > 0 && char.IsWhiteSpace(text[at - 1]) && text[at - 1] != '\n')
            at--;
        return at == 0 || text[at - 1] is '.' or '!' or '?' or ':' or '\n' or '"' or '“' or '¿' or '¡' or '-' or '•';
    }

    // A figure written in another grouping ("612 34 56 78") is the same figure.
    private static bool Holds(IReadOnlyList<Word> said, string figures, Word word) =>
        said.Any(w => w.Text == word.Text || Alike(w.Text, word.Text))
        || word.Text.Length > 2 && word.Text.All(char.IsAsciiDigit) && figures.Contains(word.Text, StringComparison.Ordinal);

    private static string Digits(string text) => string.Concat(text.Where(char.IsAsciiDigit));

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
}
