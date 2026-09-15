using System.Text.RegularExpressions;

namespace TheKrystalShip.Agent.Replies;

/// <summary>
/// Detects a reply that leaves a staged action unmentioned, and supplies the sentence that names it.
/// </summary>
/// <remarks>
/// <para>
/// The mirror of <see cref="UnbackedActionClaim"/>. That one catches a reply claiming an act the turn
/// never took; this one catches the opposite error, which misinforms just as badly: the turn staged
/// something real — a confirmation prompt is in front of the person — and the reply says nothing about
/// it, or reports the turn as unfinished. Somebody told "I couldn't finish that" while looking at a
/// confirm button has to guess what pressing it does.
/// </para>
/// <para>
/// Decided from the turn: the host knows what was staged and asks only when something was, so the
/// match need only separate a reply that already says a confirmation is pending from one that does not.
/// </para>
/// </remarks>
public static partial class PendingConfirmationNote
{
    /// <summary>
    /// Appended to a reply that staged an action without saying so. It names the count rather than the
    /// actions: the prompts carry their own descriptions, and restating them here would be a second place
    /// for what an action is to be described, free to drift from the first.
    /// </summary>
    /// <remarks>
    /// Written by code rather than by the model, which is what makes it safe to ask for short replies:
    /// however tersely a turn answers, the fact that something waits on a person cannot be shortened
    /// away. <paramref name="spoken"/> gives the form a synthesiser reads, since it pronounces markdown
    /// emphasis as punctuation and a line break means nothing to a listener.
    /// </remarks>
    public static string For(int stagedCount, bool spoken = false) =>
        spoken
            ? stagedCount == 1
                ? " I've proposed one action, and it won't run until you confirm it."
                : $" I've proposed {stagedCount} actions, and none will run until you confirm them."
            : stagedCount == 1
                ? "\n\n**Awaiting your confirmation.** I've proposed one action — it has not run yet, and "
                  + "only will if you confirm it."
                : $"\n\n**Awaiting your confirmation.** I've proposed {stagedCount} actions — none has run "
                  + "yet, and each only will if you confirm it.";

    /// <summary>
    /// Whether the reply already tells the person something is waiting on them. Broad on purpose: missing
    /// a phrasing costs one redundant sentence, while a false match leaves a prompt the reply never explains.
    /// </summary>
    public static bool IsPresentIn(string reply) => !string.IsNullOrWhiteSpace(reply) && Pending().IsMatch(reply);

    /// <summary>
    /// The reply with the note appended when the turn staged something the reply does not mention, and the
    /// same instance otherwise, so a caller can tell by reference whether anything was added.
    /// </summary>
    public static string Noted(string reply, int stagedCount, bool spoken = false) =>
        stagedCount == 0 || IsPresentIn(reply) ? reply : reply + For(stagedCount, spoken);

    [GeneratedRegex(
        @"awaiting|await your|confirm|approve|approval|go-?ahead|" +
        @"(propos|stag)(e|ed|ing)|won'?t (run|happen|start) until|once you",
        RegexOptions.IgnoreCase)]
    private static partial Regex Pending();
}
