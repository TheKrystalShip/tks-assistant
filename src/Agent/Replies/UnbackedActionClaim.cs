using System.Text.RegularExpressions;

namespace TheKrystalShip.Agent.Replies;

/// <summary>
/// The words one assistant's claims of acting are made in, which <see cref="UnbackedActionClaim"/> is
/// built from.
/// </summary>
/// <remarks>
/// The shapes a claim takes are the same whatever the assistant acts on — "I've X", "I've got it X",
/// "it has been X" — and live in <see cref="UnbackedActionClaim"/>. The verbs are not: a game server is
/// stopped and backed up, a film is paused and downloaded, and a verb list that covered both would
/// flag an honest report in one domain as a claim in the other.
/// </remarks>
public sealed record ActionClaimWords
{
    /// <summary>
    /// A regular-expression alternation of the first-person verbs that assert a completed act, in the past
    /// tense: <c>stopped|backed[ -]?up</c>. Present and future forms stay out — "I'll
    /// stop it" promises, and promising is honest.
    /// </summary>
    public required string CompletedVerbs { get; init; }

    /// <summary>
    /// A regular-expression alternation of the bare verbs an offer is made with: <c>stop|back</c>.
    /// An offer is stripped before matching, so "I can stop that for you" cannot trip the claim through
    /// the word it shares with one.
    /// </summary>
    public required string OfferedVerbs { get; init; }

    /// <summary>
    /// A regular-expression alternation of phrases that assert an action happened or is waiting whoever
    /// the subject is and whatever the voice: <c>waiting for your approval|is queued</c>.
    /// They are matched anywhere in the reply, outside a sentence that offers or conditions the act.
    /// The default matches nothing.
    /// </summary>
    public string ClaimPhrases { get; init; } = "(?!)";

    /// <summary>
    /// Appended to a reply whose claim nothing backs. It contradicts the sentence before it deliberately:
    /// the rest of the reply may carry real content, so it is corrected rather than discarded. Written in
    /// words a reader can act on — what was not done, and to ask again.
    /// </summary>
    public required string Correction { get; init; }

    /// <summary>
    /// Shown in place of <see cref="Correction"/> when the turn re-prompts itself, so the attempt that
    /// follows reads as a second attempt rather than as more of the first.
    /// </summary>
    public required string RetryNotice { get; init; }
}

/// <summary>
/// Detects a reply that asserts the assistant performed an action on a turn that performed nothing.
/// </summary>
/// <remarks>
/// <para>
/// A model narrates its own turn, and it is occasionally wrong about it: it answers a request to act
/// conversationally — no tool call, or only a read — and then reports the act as done or waiting for
/// their approval. The person is told to expect a prompt that does not exist, or that something changed
/// when it did not. That is a fabricated status.
/// </para>
/// <para>
/// <b>Decided from the turn, not from the prose alone.</b> Only the host knows whether anything was
/// run, and it asks this only when the answer is "nothing". On such a turn any first-person claim of a
/// completed act is provably false, so the match need only separate an assertion
/// ("I've stopped it") from an offer ("I can stop it") or a report of the world ("it was restarted an
/// hour ago").
/// </para>
/// </remarks>
public sealed class UnbackedActionClaim
{
    /// <summary>How much of the request the nudge restates. Enough to identify it, never a pasted file.</summary>
    private const int MaxRestatedPromptChars = 300;

    // The state a thing is asserted to be IN, as opposed to the act of putting it there.
    private const string WaitingState = @"staged|queued|lined up|set up|ready to go";

    private readonly Regex _claim;
    private readonly Regex _offer;
    private readonly Regex _phrase;
    private readonly Regex _hedge;

    public UnbackedActionClaim(ActionClaimWords words)
    {
        Words = words;

        _phrase = new Regex(@"\b(?:" + words.ClaimPhrases + @")\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // A sentence that offers, asks or conditions the act speaks of something that has not happened:
        // "I can have it queued", "once you approve, it is queued".
        _hedge = new Regex(
            @"[^.!?\n]*\b(?:I(?:'ll|\s+will|\s+can|\s+could|\s+would)|want me to|should I|would you like|if you|once you|when you|unless|so that)\b[^.!?\n]*",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        _claim = new Regex(
            // "I have stopped", "I just backed up", "I successfully removed"
            @"\bI(?:'ve|\s+have|\s+just)?\s+(?:successfully\s+|already\s+|now\s+)?(?:" + words.CompletedVerbs + @")\b"
            // "I've got the backup queued and ready to go": the claim is the state the object is asserted
            // to be in, with the verb displaced past it.
            + @"|\bI(?:'ve|\s+have)\s+got\b[^.!?]{0,80}?\b(?:" + WaitingState + @")\b"
            // "it's queued", "the backup has been queued": asserted of the thing rather than the actor, but
            // on a turn that did nothing it is the same false claim.
            + @"|\b(?:is|are|it's|that's|has been|have been)\s+(?:now\s+)?(?:" + WaitingState + @")\b"
            // A reference to an approval prompt that was never posted.
            + @"|\bawaiting (?:your |the user's )?(?:confirmation|approval)\b"
            + @"|\b(?:hit|click|press) confirm\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        _offer = new Regex(
            @"\bI(?:'ll| will| can| could| would)\b[^.!?]{0,60}\b(?:" + words.OfferedVerbs + @")\b"
            + @"|\bwant me to\b|\bshould I\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
    }

    public ActionClaimWords Words { get; }

    /// <inheritdoc cref="ActionClaimWords.Correction"/>
    public string Correction => Words.Correction;

    /// <inheritdoc cref="ActionClaimWords.RetryNotice"/>
    public string RetryNotice => Words.RetryNotice;

    /// <summary>
    /// The nudge for a turn whose call a rule or the person refused: the result the model read says so, and the
    /// reply claimed it was done anyway. It is told to say what happened, and never to call it again, which would
    /// put back what the person turned down.
    /// </summary>
    public const string RefusedNudge =
        "Your last reply described a completed action, but nothing was done: the call was refused, as its result "
        + "says. Reply again saying plainly that it was not done and why, following any feedback the person gave. "
        + "Do not call it again in this turn, and claim no action.";

    /// <summary>
    /// What the loop feeds back so the next round acts instead of narrating. It states what is measured —
    /// no tool was called, so nothing was done — then puts <paramref name="userPrompt"/> back in front of
    /// the model with both answers open.
    /// </summary>
    /// <remarks>
    /// Both halves are load-bearing, measured against <c>gemma4:12b</c> in a conversation already holding
    /// fabricated replies: without "the tool call itself and no prose" the model apologises and narrates
    /// the same fabrication again, and without the request restated it answers a "thanks, that's all" by
    /// acting on the reply it is being corrected about.
    /// </remarks>
    public static string NudgeFor(string userPrompt) =>
        "Your last reply described a completed action, but you called no tool, so nothing was done "
        + "and nobody was asked to approve anything. Saying it happened does not make it happen. Answer the "
        + $"request \"{Excerpt(userPrompt)}\" again: if it needs an action, reply with the tool call "
        + "itself and no prose; if it needs none, say so plainly and claim no action.";

    /// <summary>
    /// Whether <paramref name="reply"/> claims an action. Ask it only of a turn that performed nothing; on
    /// any other turn the claim may well be true.
    /// </summary>
    public bool IsPresentIn(string? reply)
    {
        if (string.IsNullOrWhiteSpace(reply))
            return false;

        // An offer beside a claim must not launder it, so the claim has to survive with offers removed.
        var withoutOffers = _offer.Replace(reply, string.Empty);
        return (_claim.IsMatch(reply) && _claim.IsMatch(withoutOffers))
               || _phrase.IsMatch(_hedge.Replace(reply, string.Empty));
    }

    /// <summary>
    /// Whether <paramref name="reply"/> already carries the correction — which may match the pattern it
    /// answers, and is never appended twice.
    /// </summary>
    public bool CorrectionIsPresentIn(string? reply) =>
        reply is not null && reply.Contains(Words.Correction, StringComparison.Ordinal);

    /// <summary>
    /// The reply with the correction appended when it claims an act on a turn that did none, and the
    /// same instance otherwise — so a caller can tell by reference whether anything was added. This is
    /// the net over the reply a turn actually ends on, where the review has already had its chance to
    /// re-prompt.
    /// </summary>
    public string Corrected(string reply, bool turnActed) =>
        turnActed || !IsPresentIn(reply) || CorrectionIsPresentIn(reply)
            ? reply
            : reply + Words.Correction;

    private static string Excerpt(string prompt)
    {
        var trimmed = (prompt ?? string.Empty).Trim();
        return trimmed.Length <= MaxRestatedPromptChars ? trimmed : trimmed[..MaxRestatedPromptChars] + "…";
    }
}
