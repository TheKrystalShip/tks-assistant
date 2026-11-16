namespace TheKrystalShip.Llm.Agent;

/// <summary>
/// Shortens a tool result to what the model's context can afford, the same way for every tool, and pages
/// through a result that was cut.
/// </summary>
/// <remarks>
/// A cut result ends with OpenCode's marker, naming the lines shown and the lines there are, and where the rest
/// is: here, <see cref="ReadResultTool"/> with the call's id and the line to read from, since a plugin's
/// assistant has no file to read the whole result from.
/// </remarks>
internal static class ToolResultText
{
    /// <summary>
    /// <paramref name="text"/> cut after the last whole line that fits <paramref name="limit"/> characters,
    /// followed by the marker naming <paramref name="callId"/>. A first line longer than the limit is cut
    /// inside the line, since nothing else could be shown. Text within the limit is returned as it is.
    /// </summary>
    public static string Truncate(string text, int limit, string callId) =>
        limit < 1 || text.Length <= limit ? text : Page(text, 1, null, limit, callId);

    /// <summary>
    /// The lines of <paramref name="text"/> from line <paramref name="offset"/> (1-based), at most
    /// <paramref name="lines"/> of them when given, cut to <paramref name="limit"/> characters at a line break,
    /// with the marker when anything after them is left out.
    /// </summary>
    public static string Page(string text, int offset, int? lines, int limit, string callId)
    {
        var all = Lines(text);
        var first = Math.Clamp(offset, 1, Math.Max(all.Count, 1));
        var available = all.Count - first + 1;
        var wanted = lines is { } count ? Math.Min(Math.Max(count, 1), available) : available;

        var shown = new System.Text.StringBuilder();
        var taken = 0;
        var lastLineCut = false;
        for (var i = 0; i < wanted; i++)
        {
            var line = all[first - 1 + i];
            var needed = (taken > 0 ? 1 : 0) + line.Length;
            if (limit > 0 && shown.Length + needed > limit)
            {
                if (taken == 0)
                {
                    shown.Append(line, 0, Math.Max(limit, 1));
                    taken = 1;
                    lastLineCut = true;
                }
                break;
            }

            if (taken > 0)
                shown.Append('\n');
            shown.Append(line);
            taken++;
        }

        var last = first + taken - 1;
        if (last >= all.Count && !lastLineCut)
            return shown.ToString();

        return shown
            + $"\n[showing lines {first}-{last} of {all.Count}{(lastLineCut ? " (last line cut)" : "")}; "
            + $"read on with {ReadResultTool.Name}, call_id \"{callId}\", offset {last + 1}]";
    }

    /// <summary>The lines of <paramref name="text"/>; a final line break ends the last line and adds none.</summary>
    private static List<string> Lines(string text)
    {
        var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        if (lines.Count > 1 && lines[^1].Length == 0)
            lines.RemoveAt(lines.Count - 1);
        return lines;
    }
}
