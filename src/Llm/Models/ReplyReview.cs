namespace TheKrystalShip.Llm.Models;

/// <summary>
/// The host's verdict on a reply the model has just produced, evaluated by the agent loop before
/// the turn is recorded and handed over. The library owns the loop, the host owns the policy — only
/// the host knows what the turn was supposed to do and what it actually did.
/// </summary>
/// <param name="Nudge">
/// Model-facing instruction that runs the turn for another round with this reply and the nudge
/// appended to the working list. The loop honours one retry per turn; a second request to retry is
/// treated as an amendment, so a host cannot spin the loop on a model that keeps making the same
/// reply.
/// </param>
/// <param name="Amendment">
/// User-facing text appended to the reply — shown, recorded, and part of the turn's final text. The
/// reply is already on a screen by the time it is reviewed, so a verdict that contradicts it can
/// only add to it, never take it back.
/// </param>
public sealed record ReplyReview(string? Nudge = null, string? Amendment = null)
{
    /// <summary>The name of the check that spoke; null when the host names none.</summary>
    public string? Check { get; init; }

    /// <summary>The reply stands as written.</summary>
    public static ReplyReview Accept { get; } = new();

    /// <summary>Run another round with <paramref name="nudge"/>, optionally qualifying what was already shown.</summary>
    public static ReplyReview Retry(string nudge, string? amendment = null) => new(nudge, amendment);

    /// <summary>Keep the reply, with <paramref name="amendment"/> appended to it.</summary>
    public static ReplyReview Amend(string amendment) => new(null, amendment);

    public bool WantsRetry => !string.IsNullOrEmpty(Nudge);

    /// <summary>
    /// The nudge as the model reads it: in the user role, which is the only one a chat template takes
    /// mid-conversation, inside the marker the base prompt names as the harness's, so it is never read
    /// as the person speaking. The rejected reply was taken back, so the frame says the person never read
    /// it: an apology for it would be to someone who saw nothing.
    /// </summary>
    public string FramedNudge =>
        $"<reply-review>\nYour last reply was taken back; the person has not seen it. {Nudge}\n"
        + "Write the reply the person reads as your first answer to them.\n</reply-review>";

    public bool HasAmendment => !string.IsNullOrEmpty(Amendment);
}
