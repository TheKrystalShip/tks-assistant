namespace TheKrystalShip.Agent.Plugin;

/// <summary>
/// What a domain throws for "you may not" or "it does not exist". The tool answers with
/// <see cref="Exception.Message"/> as an error result the model reads; nothing is logged, because a
/// refusal is a correct answer and not a fault. A confirmed, kept or undone action that throws one ends
/// as failed with the same message.
/// </summary>
public sealed class ToolRefusal(string message) : Exception(message)
{
    /// <summary>What the model is told to do after a refusal that no retry changes.</summary>
    private const string SayOnce = "Tell them plainly, once, and do not retry.";

    /// <summary>
    /// The product refused the person for want of a permission. <paramref name="phrase"/> says what they
    /// may not do as a verb phrase ("restart a server", "edit a recipe"); <paramref name="scope"/> names
    /// what it was refused on, when that helps ("Ketchup").
    /// </summary>
    public static ToolRefusal NotAllowed(string phrase, string? scope = null) =>
        new($"Refused: the person is not allowed to {phrase.Trim()}{(string.IsNullOrWhiteSpace(scope) ? "" : $" ({scope.Trim()})")}. "
            + "Tell them plainly, once, that they need someone with that permission, and do not retry.");

    /// <summary>The product did not accept the person's sign-in: it has ended, and only they can renew it.</summary>
    public static ToolRefusal SignedOut() =>
        new("Refused: the person's sign-in has ended, so nothing was done. Tell them plainly, once, to sign in again, and do not retry.");
}
