namespace TheKrystalShip.Agent.Prompts;

/// <summary>
/// Renders free text somebody chose — a server's display name, a room's name — for the places the
/// model reads it back as data.
/// </summary>
/// <remarks>
/// <para>
/// Such a label lands verbatim in front of the model on every turn. What could confuse it is a double
/// quote that ends the value early and lets the rest read as prose outside it: the "close the quote and
/// append a sentence" break-out. Escaping the backslash and the quote keeps the whole label inside one
/// quoted value, so it cannot forge the surrounding structure or a second list entry.
/// </para>
/// <para>
/// This cannot stop a label that reads as a fluent instruction inside its own quotes; escaping is the
/// structural half. A standing note that a quoted name is a name and never a command is the semantic
/// half, and it belongs beside the list. Together they are a mitigation, not a guarantee.
/// </para>
/// </remarks>
public static class PromptLabel
{
    /// <summary>
    /// The label as a quoted, escaped value. A label with no backslash or quote renders identically to
    /// a plain quoted string, so an ordinary name is unchanged. Control characters are the caller's to
    /// strip before a label is ever stored.
    /// </summary>
    public static string Quoted(string? label) =>
        "\"" + (label ?? string.Empty).Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
}
