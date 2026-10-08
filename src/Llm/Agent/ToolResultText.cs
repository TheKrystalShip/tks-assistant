namespace TheKrystalShip.Llm.Agent;

/// <summary>
/// Shortens a tool result to what the model's context can afford, the same way for every tool.
/// </summary>
internal static class ToolResultText
{
    /// <summary>
    /// <paramref name="text"/> cut after the last whole line that fits <paramref name="limit"/>
    /// characters, followed by a footer saying how much was left out and that the tool can be called
    /// again for the rest. A first line longer than the limit is cut inside the line, since nothing
    /// else could be shown. Text within the limit is returned as it is.
    /// </summary>
    public static string Truncate(string text, int limit)
    {
        if (limit < 1 || text.Length <= limit)
            return text;

        // Searching backwards from `limit` inclusive: a break at index i keeps i characters.
        var cut = text.LastIndexOf('\n', limit);
        if (cut <= 0)
            cut = limit;

        var kept = text[..cut].TrimEnd('\r');
        var omitted = text.Length - kept.Length;
        return $"{kept}\n[... {omitted} more characters not shown; ask the tool for the rest, e.g. with an offset]";
    }
}
