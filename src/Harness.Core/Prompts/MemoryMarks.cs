using System.Text;

namespace TheKrystalShip.Harness.Prompts;

/// <summary>
/// The marks round a base prompt's wording about the person's memory: <c>&lt;!-- memory --&gt;</c> opens a span and
/// <c>&lt;!-- /memory --&gt;</c> closes it, each on a line of its own or inside a line. The marks never reach the model: an
/// agent with memory reads the prompt with every mark dropped (a mark on a line of its own with its line break), and an
/// agent without reads it with every span dropped too, a span of whole lines with its line break.
/// </summary>
public static class MemoryMarks
{
    /// <summary>The mark that opens a span about the memory.</summary>
    public const string Open = "<!-- memory -->";

    /// <summary>The mark that closes it.</summary>
    public const string Close = "<!-- /memory -->";

    /// <summary>
    /// <paramref name="text"/> as an agent with or without <paramref name="memory"/> reads it; <paramref name="spans"/> is
    /// how many spans it holds.
    /// </summary>
    public static string Apply(string text, bool memory, out int spans)
    {
        spans = 0;
        var result = new StringBuilder(text.Length);
        var at = 0;
        while (at < text.Length)
        {
            var open = text.IndexOf(Open, at, StringComparison.Ordinal);
            var close = open < 0 ? -1 : text.IndexOf(Close, open + Open.Length, StringComparison.Ordinal);
            if (close < 0)
                break;
            spans++;
            var end = close + Close.Length;
            if (memory)
            {
                result.Append(text, at, open - at);
                result.Append(Unmarked(text, open, end));
            }
            else
            {
                var startsLine = open == 0 || text[open - 1] == '\n';
                var endsLine = end == text.Length || text[end] == '\n';
                var keep = open - at;
                if (startsLine && endsLine)
                {
                    // Whole lines go with their line break: the one after them, or before them at the end of the text.
                    if (end < text.Length)
                        end++;
                    else if (keep > 0)
                        keep--;
                }

                result.Append(text, at, keep);
            }

            at = end;
        }

        if (at < text.Length)
            result.Append(text, at, text.Length - at);
        return result.ToString();
    }

    // The span from its opening mark to the end of its closing one, with both marks dropped.
    private static string Unmarked(string text, int open, int end)
    {
        var span = text[open..end];
        return Drop(Drop(span, Open, open == 0 || text[open - 1] == '\n', after: true), Close, end == text.Length || text[end] == '\n', after: false);
    }

    // A mark taken out of the start or the end of a span; on a line of its own, with the line break that joins it to the span.
    private static string Drop(string span, string mark, bool ownLine, bool after)
    {
        if (after)
        {
            var rest = span[mark.Length..];
            return ownLine && rest.StartsWith('\n') ? rest[1..] : rest;
        }

        var before = span[..^mark.Length];
        return ownLine && before.EndsWith('\n') ? before[..^1] : before;
    }
}
