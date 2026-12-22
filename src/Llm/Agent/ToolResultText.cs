namespace TheKrystalShip.Llm.Agent;

/// <summary>
/// Shortens a tool result to what the model's context can afford, the same way for every tool.
/// </summary>
/// <remarks>
/// A cut result ends with OpenCode's marker, naming the lines shown and the lines there are, and where the rest
/// is: the result's path under <see cref="Files.FileTools.ResultsPath"/> and the line to read on from with <c>read</c>, the
/// cut line itself when one was cut.
/// </remarks>
internal static class ToolResultText
{
    /// <summary>
    /// <paramref name="text"/> cut after the last whole line that fits <paramref name="limit"/> characters,
    /// followed by the marker naming the result of <paramref name="callId"/>. A first line longer than the limit is cut
    /// inside the line, since nothing else could be shown. Text within the limit is returned as it is.
    /// </summary>
    public static string Truncate(string text, int limit, string callId)
    {
        if (limit < 1 || text.Length <= limit)
            return text;

        var all = Lines(text);
        var shown = new System.Text.StringBuilder();
        var taken = 0;
        var lastLineCut = false;
        foreach (var line in all)
        {
            var needed = (taken > 0 ? 1 : 0) + line.Length;
            if (shown.Length + needed > limit)
            {
                if (taken == 0)
                {
                    shown.Append(line, 0, limit);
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

        if (taken >= all.Count && !lastLineCut)
            return shown.ToString();

        return shown
            + $"\n[showing lines 1-{taken} of {all.Count}{(lastLineCut ? " (last line cut)" : "")}; "
            + $"read on with {Files.FileTools.Read}, path \"{Files.FileTools.ResultPath(callId)}\", offset {(lastLineCut ? taken : taken + 1)}]";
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
