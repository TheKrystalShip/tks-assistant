using System.Text;

namespace TheKrystalShip.Llm.Context;

/// <summary>
/// The text of a checkpoint summary: the sections the summarizer writes, followed by a section the
/// harness appends itself carrying the person's own messages word for word. The harness writes that
/// section because a model asked to quote drifts, and reads it back when a later compaction merges
/// into the summary.
/// </summary>
internal static class SummaryDocument
{
    /// <summary>The heading of the harness-written section.</summary>
    public const string UserMessagesHeading = "## User messages";

    private const string Truncated = " [truncated]";

    /// <summary>
    /// Splits a stored summary into the summarizer's part and the person's messages, oldest first. A
    /// summary without the section (a legacy one) is all summarizer part.
    /// </summary>
    public static (string Body, List<string> UserMessages) Split(string? summary)
    {
        var messages = new List<string>();
        if (string.IsNullOrWhiteSpace(summary))
            return (string.Empty, messages);

        var at = summary.IndexOf(UserMessagesHeading, StringComparison.Ordinal);
        if (at < 0 || (at > 0 && summary[at - 1] != '\n'))
            return (summary.Trim(), messages);

        var current = new List<string>();
        void Flush()
        {
            if (current.Count > 0)
                messages.Add(string.Join('\n', current));
            current.Clear();
        }

        var lines = summary[(at + UserMessagesHeading.Length)..].Split('\n');
        // The rest of the heading line is not a message; every message line carries the quote mark.
        foreach (var line in lines.Skip(1))
        {
            var text = line.TrimEnd('\r');
            if (text.StartsWith('>'))
                current.Add(text.Length > 1 && text[1] == ' ' ? text[2..] : text[1..]);
            else
                Flush();
        }

        Flush();
        return (summary[..at].Trim(), messages);
    }

    /// <summary>
    /// Joins the summarizer's part and as many of the person's messages as fit in
    /// <paramref name="messageChars"/> characters, keeping the newest. A message larger than the whole
    /// allowance is cut to it and marked.
    /// </summary>
    public static string Compose(string body, IReadOnlyList<string> userMessages, int messageChars)
    {
        var kept = new List<string>();
        var used = 0;
        for (var i = userMessages.Count - 1; i >= 0; i--)
        {
            var message = userMessages[i];
            var cost = message.Length + 2;
            if (used + cost > messageChars)
            {
                if (kept.Count == 0 && messageChars > Truncated.Length)
                    kept.Add(message[..(messageChars - Truncated.Length)] + Truncated);
                break;
            }

            kept.Add(message);
            used += cost;
        }

        if (kept.Count == 0)
            return body.Trim();

        kept.Reverse();
        var sb = new StringBuilder(body.Trim());
        sb.Append("\n\n").Append(UserMessagesHeading).Append(" (word for word, oldest first)\n");
        foreach (var message in kept)
        {
            sb.Append('\n');
            foreach (var line in message.Split('\n'))
                sb.Append("> ").Append(line.TrimEnd('\r')).Append('\n');
        }

        return sb.ToString().TrimEnd();
    }
}
