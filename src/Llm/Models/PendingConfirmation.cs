namespace TheKrystalShip.Llm.Models;

/// <summary>The ways a proposal ends, as <see cref="ConfirmationResolution.Status"/> names them.</summary>
public static class ConfirmationStatus
{
    /// <summary>The person confirmed it and it ran; <see cref="ConfirmationResolution.Result"/> says what came of it.</summary>
    public const string Confirmed = "confirmed";

    /// <summary>The person turned it down.</summary>
    public const string Declined = "declined";

    /// <summary>It lapsed with nobody deciding.</summary>
    public const string Expired = "expired";

    /// <summary>
    /// The person confirmed it and running it failed, or undid a change and the undo failed;
    /// <see cref="ConfirmationResolution.Result"/> says how.
    /// </summary>
    public const string Failed = "failed";

    /// <summary>A change the person kept, or whose undo lapsed.</summary>
    public const string Kept = "kept";

    /// <summary>A change the person undid.</summary>
    public const string Undone = "undone";

    /// <summary>Every status a resolution may carry.</summary>
    public static IReadOnlyList<string> All { get; } = [Confirmed, Declined, Expired, Failed, Kept, Undone];
}

/// <summary>One thing a change edited: the whole text before and after, for a surface's diff.</summary>
/// <param name="Path">What was edited.</param>
/// <param name="Before">The text before.</param>
/// <param name="After">The text after.</param>
/// <param name="StartLine">The line number of the first line of both texts; null for 1.</param>
public sealed record ChangeEdit(string Path, string Before, string After, int? StartLine = null);

/// <summary>How a proposal ended.</summary>
/// <param name="Status">One of <see cref="ConfirmationStatus"/>.</param>
/// <param name="Result">What running it came to, in the words the person was given; null when it never ran.</param>
/// <param name="At">When it ended.</param>
public sealed record ConfirmationResolution(string Status, string? Result, DateTimeOffset At);

/// <summary>
/// An action a tool proposed and left waiting on a person: what it is, in words a surface can show, and
/// the handle the host that holds it redeems. The loop never learns what the action does; it carries
/// this beside the call's result and into the recorded turn, so a transcript shows the proposal and,
/// once it is settled, what became of it.
/// </summary>
/// <param name="Handle">Names the held action at the host that holds it.</param>
/// <param name="Verb">What the action does, as every surface names it.</param>
/// <param name="Subject">What the action is about.</param>
/// <param name="Target">What the outcome names once it has run.</param>
/// <param name="Summary">A sentence a person decides on.</param>
/// <param name="ExpiresAt">When the proposal lapses.</param>
/// <param name="Resolution">How the proposal ended; null while it waits.</param>
/// <param name="Kind">
/// <c>proposal</c>, an action that runs once confirmed, or <c>change</c>, one already taken whose undo
/// the host holds; null reads as a proposal.
/// </param>
/// <param name="Edits">What a change or edit edited; null on a proposal and on one that edited no text.</param>
/// <param name="Payload">The host's own record of how to write an edit or reverse a change; never shown to the model.</param>
public sealed record PendingConfirmation(
    string Handle,
    string Verb,
    string Subject,
    string Target,
    string Summary,
    DateTimeOffset ExpiresAt,
    ConfirmationResolution? Resolution = null,
    string? Kind = null,
    IReadOnlyList<ChangeEdit>? Edits = null,
    System.Text.Json.JsonElement? Payload = null)
{
    /// <summary>Whether the person keeps or undoes this (a change already made, or an edit not yet written) rather than confirming it.</summary>
    public bool IsChange => Kind is "change" or "edit";

    /// <summary>Whether this is an edit not written until the person keeps it.</summary>
    public bool IsEdit => Kind == "edit";
}
