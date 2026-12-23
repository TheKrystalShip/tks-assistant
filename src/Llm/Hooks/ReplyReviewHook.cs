using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Hooks;

/// <summary>
/// A host's review of each reply (<see cref="ReplyReview"/>) as a hook. A closure made for the turn holds the state the
/// verdict needs: what the turn did, and what it was sent back for already.
/// </summary>
public sealed class ReplyReviewHook(Func<string, ReplyReview> review) : ITurnHook
{
    /// <summary>The hook's name in the record.</summary>
    public const string HookName = "reply-checks";

    public string Name => HookName;

    public bool Sees(HookPoint point, string? tool) => point == HookPoint.BeforeEnd;

    public ValueTask<EndVerdict?> BeforeEndAsync(HookReply reply, CancellationToken cancellationToken)
    {
        var verdict = review(reply.Text);
        return new(verdict.WantsRetry ? EndVerdict.Rewrite(verdict.FramedNudge, verdict.Amendment)
            : verdict.HasAmendment ? EndVerdict.Amend(verdict.Amendment!)
            : null);
    }
}
