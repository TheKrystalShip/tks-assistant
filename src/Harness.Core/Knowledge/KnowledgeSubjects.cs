using System.Globalization;
using System.Text;

namespace TheKrystalShip.Harness.Knowledge;

/// <summary>
/// Which of the knowledge's subjects a message names. By meaning, another subject's section scores nearly as high as the
/// right one, so a score cannot tell them apart; a message that names a subject is answered from that subject's sections.
/// </summary>
public static class KnowledgeSubjects
{
    /// <summary>
    /// The subjects among <paramref name="subjects"/> that <paramref name="message"/> names: every word of the subject
    /// appears in the message, in order and next to each other, accents folded and case ignored. A subject of several
    /// words (<c>Project Zomboid</c>) is named only by all of them. Each subject once, as it was given.
    /// </summary>
    public static IReadOnlyList<string> Named(string? message, IEnumerable<string> subjects)
    {
        var words = Words(message);
        var named = new List<string>();
        foreach (var subject in subjects.Distinct(StringComparer.Ordinal))
        {
            var wanted = Words(subject);
            if (wanted.Count > 0 && Contains(words, wanted))
                named.Add(subject);
        }

        return named;
    }

    // Whether the words of the subject stand in the message one after the other.
    private static bool Contains(List<string> words, List<string> wanted)
    {
        for (var start = 0; start + wanted.Count <= words.Count; start++)
        {
            var at = 0;
            while (at < wanted.Count && words[start + at] == wanted[at])
                at++;
            if (at == wanted.Count)
                return true;
        }

        return false;
    }

    // Every run of letters and digits, lower-cased with the accents taken off.
    internal static List<string> Words(string? text)
    {
        var words = new List<string>();
        var word = new StringBuilder();
        foreach (var c in (text ?? string.Empty) + " ")
        {
            if (char.IsLetterOrDigit(c))
            {
                word.Append(c);
                continue;
            }

            if (word.Length > 0)
            {
                words.Add(Fold(word.ToString()));
                word.Clear();
            }
        }

        return words;
    }

    internal static string Fold(string word)
    {
        var decomposed = word.ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var folded = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                folded.Append(c);
        }

        return folded.ToString().Normalize(NormalizationForm.FormC);
    }
}
