using System.Text.RegularExpressions;

namespace TheKrystalShip.Assistant.LongPast;

/// <summary>
/// The sentences of a text, cut as memhole cuts them (github.com/nanafy/memhole, <c>core/sentences.ts</c>): at the end of a sentence or a
/// line, none under 25 characters unless the text ends there, and none over 400.
/// </summary>
internal static partial class Sentences
{
    private const int Shortest = 25;
    private const int Longest = 400;

    public static IReadOnlyList<string> Of(string text)
    {
        var sentences = new List<string>();
        var start = 0;
        foreach (var end in End().EnumerateMatches(text))
        {
            if (end.Index - start < Shortest)
                continue;
            Close(end.Index);
            start = end.Index + end.Length;
        }

        Close(text.Length);
        return sentences;

        void Close(int end)
        {
            while (end - start > Longest)
            {
                var space = text.LastIndexOf(' ', start + Longest - 1, Longest);
                var cut = space > start + (Longest / 2) ? space : start + Longest;
                sentences.Add(text[start..cut]);
                start = cut;
            }

            if (!string.IsNullOrWhiteSpace(text[start..end]))
                sentences.Add(text[start..end]);
        }
    }

    [GeneratedRegex(@"(?<=[.!?])\s+|(?<=[。！？])|\n+")]
    private static partial Regex End();
}
