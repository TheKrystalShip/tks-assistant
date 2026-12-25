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
/// Composes checks into the review a turn's <see cref="TheKrystalShip.Llm.Hooks.ReplyReviewHook"/> runs.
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
                if (Asked(check, reply) is not { } fault)
                    continue;

                var spent = retried.GetValueOrDefault(check.Name);
                if (spent < check.Attempts)
                {
                    retried[check.Name] = spent + 1;
                    observed?.Invoke(check, fault, ReplyResolution.RePrompted);
                    return ReplyReview.Retry(fault.Nudge, fault.RetryNotice) with { Check = check.Name };
                }

                observed?.Invoke(check, fault, ReplyResolution.Corrected);
                return ReplyReview.Amend(fault.Correction) with { Check = check.Name };
            }

            return ReplyReview.Accept;
        };
    }

    // A check that breaks is named, so that what the person is told is about it and not about the review.
    private static ReplyFault? Asked(ReplyCheck check, string reply)
    {
        try
        {
            return check.Inspect(reply);
        }
        catch (Exception ex)
        {
            throw new TheKrystalShip.Llm.Hooks.HookBrokeException(check.Name, check.Name, ex);
        }
    }
}

/// <summary>The checks any assistant holds its replies to.</summary>
public static class ReplyChecks
{
    public const string FabricatedFigureName = "fabricated-figure";

    public const string DeferredLookName = "deferred-look";

    public const string UnreadResultsName = "unread-results";

    public const string UnmadeChangeName = "unmade-change";

    public const string UnbackedFollowUpName = "unbacked-follow-up";

    /// <summary>
    /// A reply that says a change was made in a turn whose every change failed or was refused, or that says one was made
    /// just now in a turn that called no tool that makes changes, or that the assistant made one in a conversation that holds
    /// none (<see cref="UnmadeChangeClaim"/>). Sent back once, then corrected: the person must not leave believing it was
    /// done. Reads <see cref="MeasuredValues"/>, so the turn must be open and its dispatcher told which tools make changes.
    /// </summary>
    public static ReplyCheck UnmadeChange() => new(UnmadeChangeName, reply =>
    {
        if (MeasuredValues.NoChangeMade && UnmadeChangeClaim.In(reply) is { } claim)
            return new ReplyFault(MeasuredValues.OnlyTurnedAway ? UnmadeChangeClaim.NudgeForTurnedAway(claim) : UnmadeChangeClaim.NudgeFor(claim), UnmadeChangeClaim.RetryNotice, UnmadeChangeClaim.Correction, claim);

        // With no change in the conversation, there is none the reply could be describing.
        if (MeasuredValues.NoChangeToName && UnmadeChangeClaim.OwnIn(reply) is { } own)
            return new ReplyFault(UnmadeChangeClaim.NudgeForUncalled(own), UnmadeChangeClaim.RetryNotice, UnmadeChangeClaim.Correction, own);

        // A turn that called no change tool may describe a change an earlier turn made; only a change claimed as done now is false.
        return MeasuredValues.NoChangeTried && UnmadeChangeClaim.NowIn(reply) is { } now
            ? new ReplyFault(UnmadeChangeClaim.NudgeForUntried(now), UnmadeChangeClaim.RetryNotice, UnmadeChangeClaim.Correction, now)
            : null;
    });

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
    /// Asked of a reply of an assistant that has tools to look with, and only when no tool ran in the turn: a turn that
    /// looked and then offered more is answering from what it read. Sent back twice, and a reply that still promises
    /// stands as written: it has nothing false in it to correct. Reads <see cref="MeasuredValues"/>.
    /// </summary>
    public static ReplyCheck DeferredLook() => new(DeferredLookName, reply =>
        !MeasuredValues.AnyToolReported && Replies.DeferredLook.In(reply) is { } promise
            ? new ReplyFault(Replies.DeferredLook.NudgeFor(promise), Replies.DeferredLook.RetryNotice, "", promise)
            : null, Attempts: 2);

    /// <summary>
    /// A reply that promises to come back to the person later while nothing will bring the assistant back
    /// (<see cref="UnbackedFollowUp"/>). <paramref name="watching"/> says whether something will as the reply is written: a monitor,
    /// or work of the conversation that reports when it ends. Sent back once, then corrected: the person must not wait for a message that never comes.
    /// </summary>
    public static ReplyCheck UnbackedFollowUpCheck(Func<bool> watching) => new(UnbackedFollowUpName, reply =>
        Replies.UnbackedFollowUp.In(reply) is { } promise && !watching()
            ? new ReplyFault(Replies.UnbackedFollowUp.NudgeFor(promise), Replies.UnbackedFollowUp.RetryNotice, Replies.UnbackedFollowUp.Correction, promise)
            : null);

    /// <summary>
    /// A figure no tool reported. Asked on any turn that called a tool, whether or not it also acted: a
    /// reply can carry out a real act and still misquote the figure beside it, and the misquote is what
    /// the reader has no way to catch. Not asked of a turn with a picture in front of the model, a tool's or one
    /// the person attached: a figure read there is in no text to hold it to. Reads <see cref="MeasuredValues"/>, so the turn must be open.
    /// </summary>
    public static ReplyCheck FabricatedFigures() => new(FabricatedFigureName, reply =>
    {
        if (!MeasuredValues.AnyToolReported || MeasuredValues.PicturesShown)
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
}
