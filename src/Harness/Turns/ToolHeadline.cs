using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Turns;

/// <summary>
/// The line that opens the text a model reads for a plugin tool's result. A small model on a chat route
/// that carries no error flag reads only the text, so the outcome class is stated in it: a failure, a
/// proposal still waiting on the person, an edit not yet written, a change the person can undo. A plain
/// success has no line.
/// </summary>
internal static class ToolHeadline
{
    internal const string Failed = "Failed: nothing was done.";
    internal const string Proposed = "Proposed: waiting for the person to confirm; nothing has run yet.";
    internal const string EditPrepared = "Edit prepared: not written until the person keeps it.";
    internal const string Changed = "Done: the person can undo it.";

    /// <summary>The headline of a result, or null for a plain success.</summary>
    public static string? Of(bool isError, PendingConfirmation? pending) =>
        isError ? Failed
        : pending is null ? null
        : pending.IsEdit ? EditPrepared
        : pending.IsChange ? Changed
        : Proposed;

    /// <summary><paramref name="text"/> led by the result's headline, when it has one.</summary>
    public static string Lead(string text, bool isError, PendingConfirmation? pending) =>
        Of(isError, pending) is { } headline ? $"{headline}\n{text}" : text;
}
