using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Hooks;

/// <summary>
/// A host's review of each reply (<see cref="ReplyReview"/>) as a hook. A closure made for the turn holds the state the
/// verdict needs: what the turn did, and what it was sent back for already.
/// </summary>
/// <param name="review">The review of the turn: what to make of a reply.</param>
/// <param name="titleOf">What a person calls a check, by its name; null leaves the name.</param>
public sealed class ReplyReviewHook(Func<string, ReplyReview> review, Func<string, string>? titleOf = null) : ITurnHook
{
    /// <summary>The hook's name in the record.</summary>
    public const string HookName = "reply-checks";

    public string Name => HookName;

    public bool Sees(HookPoint point, string? tool) => point == HookPoint.BeforeEnd;

    public ValueTask<EndVerdict?> BeforeEndAsync(HookReply reply, CancellationToken cancellationToken)
    {
        var verdict = review(reply.Text);
        var said = verdict.WantsRetry ? EndVerdict.Rewrite(verdict.FramedNudge, verdict.Amendment)
            : verdict.HasAmendment ? EndVerdict.Amend(verdict.Amendment!)
            : null;
        return new(said is not null && verdict.Check is { } check ? said with { Check = (check, titleOf?.Invoke(check) ?? check) } : said);
    }
}
