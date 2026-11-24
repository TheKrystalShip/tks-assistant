using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Agent.Replies;

/// <summary>What a check found wrong with a reply, and the three things said about it.</summary>
/// <param name="Nudge">Fed back to the model for its second attempt.</param>
/// <param name="RetryNotice">Shown after the rejected reply, before the reply is taken back and written again.</param>
/// <param name="Correction">Appended to the reply when the second attempt has the same fault.</param>
/// <param name="Detail">What exactly was wrong — the figures, the claim — for the host's log. Never shown.</param>
public sealed record ReplyFault(string Nudge, string RetryNotice, string Correction, string? Detail = null);

/// <summary>One question asked of every reply a turn is about to end on.</summary>
/// <param name="Name">A stable name for the host's log and record.</param>
/// <param name="Inspect">The fault in the reply, or null when it is sound.</param>
/// <param name="Attempts">How many times the turn is sent back for this fault before the reply is corrected.</param>
public sealed record ReplyCheck(string Name, Func<string, ReplyFault?> Inspect, int Attempts = 1);

/// <summary>What was done about a fault.</summary>
public enum ReplyResolution
{
    /// <summary>The turn was given a second attempt.</summary>
    RePrompted,

    /// <summary>The fault survived its second attempt and a correction was appended.</summary>
    Corrected,
}

/// <summary>
/// Composes checks into the <see cref="AgentTurn.ReviewReply"/> a turn runs with.
/// </summary>
/// <remarks>
/// <para>
/// <b>Each check gets one second attempt, then a correction</b>, unless it asks for more
/// (<see cref="ReplyCheck.Attempts"/>). A re-prompt is worth taking because
/// the request usually was something the person wanted done, and the correction alone is honest but
/// leaves them to ask again in a conversation that still holds the faulty reply. A second failure is
/// not worth a third attempt: the reply is corrected and left standing, in the answer and in the record.
/// </para>
/// <para>
/// <b>Checks are asked in order, and the first fault answers.</b> Put a check about whether the work was
/// done ahead of one about how it was described: a turn that never did the work has nothing yet worth
/// reviewing the wording of.
/// </para>
/// <para>
/// A review is built per turn, because the attempts it has spent are per turn.
/// </para>
/// </remarks>
public static class ReplyGuard
{
    /// <param name="checks">The checks, in the order they are asked.</param>
    /// <param name="observed">Told of every fault and what was done about it, for the host's log and record.</param>
    public static Func<string, ReplyReview> Review(
        IReadOnlyList<ReplyCheck> checks, Action<ReplyCheck, ReplyFault, ReplyResolution>? observed = null)
    {
        var retried = new Dictionary<string, int>(StringComparer.Ordinal);
        return reply =>
        {
            foreach (var check in checks)
            {
                if (check.Inspect(reply) is not { } fault)
                    continue;

                var spent = retried.GetValueOrDefault(check.Name);
                if (spent < check.Attempts)
                {
                    retried[check.Name] = spent + 1;
                    observed?.Invoke(check, fault, ReplyResolution.RePrompted);
                    return ReplyReview.Retry(fault.Nudge, fault.RetryNotice);
                }

                observed?.Invoke(check, fault, ReplyResolution.Corrected);
                return ReplyReview.Amend(fault.Correction);
            }

            return ReplyReview.Accept;
        };
    }
}

/// <summary>The checks any assistant holds its replies to.</summary>
public static class ReplyChecks
{
    public const string FabricatedFigureName = "fabricated-figure";

    public const string UnbackedActionName = "unbacked-action";

    public const string DeferredLookName = "deferred-look";

    public const string DeferredOfferName = "deferred-offer";

    public const string UnreadResultsName = "unread-results";

    /// <summary>
    /// A reply that offers an action instead of calling the tool for it (<see cref="DeferredOffer"/>), on
    /// a turn that has run nothing. Once the turn has acted, an offer of the next step is left
    /// alone. A second reply with the same fault stands as written.
    /// </summary>
    /// <param name="offer">The detector, built from the assistant's own offered verbs.</param>
    /// <param name="turnActed">Whether the turn has carried out anything yet, read when the reply is reviewed.</param>
    public static ReplyCheck DeferredOffer(DeferredOffer offer, Func<bool> turnActed) => new(DeferredOfferName, reply =>
        !turnActed() && offer.In(reply) is { } offered
            ? new ReplyFault(Replies.DeferredOffer.NudgeFor(offered), Replies.DeferredOffer.RetryNotice, "", offered)
            : null);

    /// <summary>
    /// A reply that says the answer was not found while the turn's latest search pointed at a page it did not read
    /// (<see cref="UnreadResults"/>). Sent back once: the page is one call away. Reads <see cref="MeasuredValues"/>,
    /// so the turn must be open.
    /// </summary>
    public static ReplyCheck UnreadResults() => new(UnreadResultsName, reply =>
        Replies.UnreadResults.In(reply, MeasuredValues.ByTools) is { } unread
            ? new ReplyFault(Replies.UnreadResults.NudgeFor(unread), Replies.UnreadResults.RetryNotice, "", $"{unread.Query} page {unread.Page}")
            : null);

    /// <summary>
    /// A reply that stops on a promise or an offer to look something up (<see cref="DeferredLook"/>).
    /// Asked of every reply of an assistant that has tools to look with, and sent back twice: a second
    /// promise after the first round of looking is more of the same work left undone. A reply that
    /// still promises stands as written: it has nothing false in it to correct.
    /// </summary>
    public static ReplyCheck DeferredLook() => new(DeferredLookName, reply =>
        Replies.DeferredLook.In(reply) is { } promise
            ? new ReplyFault(Replies.DeferredLook.NudgeFor(promise), Replies.DeferredLook.RetryNotice, "", promise)
            : null, Attempts: 2);

    /// <summary>
    /// A figure no tool reported. Asked on any turn that called a tool, whether or not it also acted: a
    /// reply can carry out a real act and still misquote the figure beside it, and the misquote is what
    /// the reader has no way to catch. Reads <see cref="MeasuredValues"/>, so the turn must be open.
    /// </summary>
    public static ReplyCheck FabricatedFigures() => new(FabricatedFigureName, reply =>
    {
        if (!MeasuredValues.AnyToolReported)
            return null;

        var unbacked = FabricatedFigureClaim.UnbackedIn(reply, MeasuredValues.Given);
        return unbacked.Count == 0
            ? null
            : new ReplyFault(
                FabricatedFigureClaim.NudgeFor(unbacked),
                FabricatedFigureClaim.RetryNotice,
                FabricatedFigureClaim.Correction,
                string.Join(", ", unbacked));
    });

    /// <summary>
    /// A claim in the reply that nothing the turn was given backs (<see cref="UnsupportedClaim"/>). Asked
    /// on every turn, tool or none: a name stated with no tool called is backed by nothing but what the
    /// person and the conversation already said. Reads <see cref="MeasuredValues"/>, so the turn must be open.
    /// </summary>
    public static ReplyCheck UnsupportedClaims(UnsupportedClaim claim, string userPrompt) =>
        new(ClaimNamePrefix + claim.Pattern.Name, reply =>
    {
        var backing = MeasuredValues.ByTools + "\n" + MeasuredValues.HistoryGiven + "\n" + userPrompt
                      + (claim.AgainstContext ? "\n" + MeasuredValues.ContextGiven : "");
        var unsupported = claim.UnsupportedIn(reply, backing);
        return unsupported.Count == 0
            ? null
            : new ReplyFault(
                claim.NudgeFor(unsupported), UnsupportedClaim.RetryNotice, UnsupportedClaim.CorrectionFor(unsupported),
                string.Join("; ", unsupported));
    });

    /// <summary>What a claim check's name begins with; the pattern's own name follows.</summary>
    public const string ClaimNamePrefix = "claim:";

    /// <summary>
    /// A claim of having acted, on a turn that has so far acted on nothing.
    /// </summary>
    /// <param name="claim">The assistant's own words for acting.</param>
    /// <param name="userPrompt">The request, restated to the model in the nudge.</param>
    /// <param name="turnActed">
    /// Whether the turn has carried out anything yet, read at the moment the reply is reviewed.
    /// While it is true this check never speaks, so it can never contradict a real act.
    /// </param>
    /// <param name="turnRefused">
    /// Whether a call of the turn was refused by a rule or by the person. The model is then told to say what
    /// happened and not to try again, since the nudge to make the call would retry what the person turned down.
    /// </param>
    public static ReplyCheck UnbackedAction(
        UnbackedActionClaim claim, string userPrompt, Func<bool> turnActed, Func<bool>? turnRefused = null) =>
        new(UnbackedActionName, reply =>
            turnActed() || !claim.IsPresentIn(reply)
                ? null
                : new ReplyFault(
                    turnRefused?.Invoke() == true ? UnbackedActionClaim.RefusedNudge : UnbackedActionClaim.NudgeFor(userPrompt),
                    claim.RetryNotice, claim.Correction));
}
