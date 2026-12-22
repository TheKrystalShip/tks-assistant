using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Turns;

/// <summary>
/// The line that opens the text a model reads for a plugin tool's result. A small model on a chat route
/// that carries no error flag reads only the text, so the outcome class is stated in it: a failure, or a
/// change the person can undo. A plain success has no line. A failed call may have done part of its work, or all of it
/// before its answer was lost, so the line says that the call failed and the text says what was done.
/// </summary>
internal static class ToolHeadline
{
    internal const string Failed = "Failed: the call did not succeed.";
    internal const string Changed = "Done: the person can undo it.";

    /// <summary>The headline of a result, or null for a plain success.</summary>
    public static string? Of(bool isError, PendingConfirmation? pending) =>
        isError ? Failed
        : pending is { IsChange: true } ? Changed
        : null;

    /// <summary>A failure's text without the headline that leads it.</summary>
    public static string WithoutFailed(string text) =>
        text.StartsWith(Failed + "\n", StringComparison.Ordinal) ? text[(Failed.Length + 1)..] : text;

    /// <summary>What the model reads of a call that changes things and gave no answer: whether it ran is not known.</summary>
    public const string MayHaveRun =
        "It may or may not have run: check what it was meant to change before repeating it, or tell the person.";

    /// <summary><paramref name="text"/> led by the result's headline, when it has one.</summary>
    public static string Lead(string text, bool isError, PendingConfirmation? pending) =>
        Of(isError, pending) is { } headline ? $"{headline}\n{text}" : text;
}
