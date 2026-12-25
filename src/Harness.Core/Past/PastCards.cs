using System.Text.RegularExpressions;

using TheKrystalShip.Harness.Person;

namespace TheKrystalShip.Harness.Past;

/// <summary>
/// Which of the past turns a reply was given it drew on, so that the harness names their conversations under the answer and the model
/// writes no link. A turn is one the reply repeats: words and figures that stand in the turn and that the question did not bring, each
/// counting the less the more of the turns hold it, and a figure twice a word.
/// </summary>
/// <remarks>
/// One word is enough of a turn the model picked as an answer when it read the matches. A turn that was only found is one of ten that lie
/// near the question, and shares a word with many a reply that found nothing: it takes two words, or a figure (<c>tools/past-search</c>).
/// </remarks>
internal static partial class PastCards
{
    /// <summary>What a turn must reach: one word of its own that the question did not hold.</summary>
    private const double Least = 1.0;

    /// <summary>The share of the best turn's score another needs to be named beside it.</summary>
    private const double Share = 0.5;

    /// <summary>The fewest letters a word needs to say anything; a figure needs none.</summary>
    private const int Letters = 4;

    /// <summary>
    /// What a reply is made of whatever it is about, and one that found nothing most of all: the words of telling, having, finding and being
    /// polite that the memory's list has no use for.
    /// </summary>
    private static readonly HashSet<string> Telling = new(StringComparer.Ordinal)
    {
        // English
        "from", "they", "just", "said", "told", "into", "only", "their", "here", "mentioned", "conversation", "conversations",
        "about", "have", "that", "which", "with", "your", "does", "tell", "find", "found", "know", "remember", "sorry", "could", "would", "this",
        "there", "what", "when", "where", "been", "were", "will", "them", "then", "than", "these", "those", "some", "more", "very", "also", "like",
        "want", "need", "please", "nothing", "anything", "something", "information", "record", "records", "looking", "previous", "past", "details",
        "specific", "save", "saved", "memory", "memories", "asked", "says", "short", "write",
        // Spanish
        "unos", "unas", "sobre", "tienes", "tenia", "estaba", "estaban", "fueron", "hace", "haces", "hizo", "dije", "dijiste", "dijo", "veces", "solo",
        "cada", "otra", "otro", "mucho", "todo", "toda", "todos", "todas", "conversacion", "conversaciones", "comentaste", "mencionaste",
        "pero", "tengo", "encuentro", "encontrado", "encontre", "registrado", "registro", "registros", "recuerdo", "recordar", "ninguna", "ninguno",
        "informacion", "especifica", "especifico", "anteriores", "nada", "algo", "esta", "este", "esto", "estos", "estas", "esos", "esas", "porque",
        "tambien", "donde", "quien", "cual", "cuando", "siento", "buen", "buena", "quieres", "puedo", "puedes", "decir", "dime", "dices",
        "especificaste", "detalle", "detalles", "aparece", "memoria",
        // Catalan
        "pels", "unes", "tenir", "vas", "encara", "nomes", "tota", "tots", "totes", "vegades", "conversa", "converses", "dius", "deies",
        "trobat", "trobo", "informacio", "especific", "anteriors", "recordo", "registrat", "aixo", "aquest", "aquesta", "aquests", "aquestes",
        "tambe", "molt", "vols", "pots", "digues", "menciona", "mencionar", "apareix", "perque",
    };

    /// <summary>The turns <paramref name="reply"/> repeats, best first, by their places in <paramref name="shown"/>.</summary>
    /// <param name="reply">What the assistant answered.</param>
    /// <param name="question">What the person asked, whose own words show nothing.</param>
    /// <param name="shown">What each turn said that the model was shown, and whether it was picked as an answer when the matches were read.</param>
    public static IReadOnlyList<int> DrawnOn(string reply, string question, IReadOnlyList<(string Text, bool Picked)> shown)
    {
        var said = Words(reply);
        said.ExceptWith(Words(question));
        var held = shown.Select(turn =>
        {
            var words = Words(turn.Text);
            words.IntersectWith(said);
            return words;
        }).ToList();
        var scores = held.Select((words, i) => shown[i].Picked || words.Count > 1 || words.Any(IsFigure)
            ? words.Sum(w => (IsFigure(w) ? 2.0 : 1.0) / held.Count(h => h.Contains(w))) : 0).ToList();
        var best = scores.DefaultIfEmpty(0).Max();
        return best < Least
            ? []
            : [.. Enumerable.Range(0, scores.Count).Where(i => scores[i] >= Math.Max(Least, best * Share)).OrderByDescending(i => scores[i])];
    }

    // A figure of one digit stands in every other text.
    private static bool IsFigure(string word) => word.Count(char.IsAsciiDigit) > 1;

    private static HashSet<string> Words(string text) =>
        [.. Word().Matches(Accents.Fold(text)).Select(m => m.Value)
            .Where(w => w.Any(char.IsAsciiDigit) || w.Length >= Letters && !MemoryMatches.FunctionWords.Contains(w) && !Telling.Contains(w))];

    // A run of letters and digits; a figure keeps the point or the comma inside it.
    [GeneratedRegex(@"[^\W_]+(?:[.,]\d+)*")]
    private static partial Regex Word();
}
