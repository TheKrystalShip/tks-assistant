namespace TheKrystalShip.Llm.Models;

/// <summary>The ways a change ends, as <see cref="ConfirmationResolution.Status"/> names them.</summary>
public static class ConfirmationStatus
{
    /// <summary>The person undid it and the undo failed; <see cref="ConfirmationResolution.Result"/> says how.</summary>
    public const string Failed = "failed";

    /// <summary>The person kept it.</summary>
    public const string Kept = "kept";

    /// <summary>The person undid it.</summary>
    public const string Undone = "undone";

    /// <summary>Every status a resolution may carry.</summary>
    public static IReadOnlyList<string> All { get; } = [Failed, Kept, Undone];
}

/// <summary>One thing a change edited: the whole text before and after, for a surface's diff.</summary>
/// <param name="Path">What was edited.</param>
/// <param name="Before">The text before.</param>
/// <param name="After">The text after.</param>
/// <param name="StartLine">The line number of the first line of both texts; null for 1.</param>
public sealed record ChangeEdit(string Path, string Before, string After, int? StartLine = null);

/// <summary>How a change ended.</summary>
/// <param name="Status">One of <see cref="ConfirmationStatus"/>.</param>
/// <param name="Result">What undoing it came to, in the words the person was given; null when it was kept.</param>
/// <param name="At">When it ended.</param>
public sealed record ConfirmationResolution(string Status, string? Result, DateTimeOffset At);

/// <summary>
/// A change a tool made that the person may undo: what it did, in words a surface can show, and the handle
/// and payload the host reverses it with. The loop never learns what the change does; it carries this beside
/// the call's result and into the recorded turn, so a transcript shows the change and, once it is settled,
/// whether it was kept.
/// </summary>
/// <param name="Handle">Names the change at the host.</param>
/// <param name="Verb">What the change did, as every surface names it.</param>
/// <param name="Subject">What it changed.</param>
/// <param name="Target">What the outcome names.</param>
/// <param name="Summary">A sentence saying what was done.</param>
/// <param name="ExpiresAt">The latest representable time: a change never lapses.</param>
/// <param name="Resolution">How the change ended; null while the person has not decided.</param>
/// <param name="Kind"><c>change</c>; a record may hold a kind this package does not name, which reads as ended.</param>
/// <param name="Edits">What the change edited; null on one that edited no text.</param>
/// <param name="Payload">The host's own record of how to reverse it; never shown to the model.</param>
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
    /// <summary>Whether this is a change the person keeps or undoes.</summary>
    public bool IsChange => Kind is "change";
}

/// <summary>
/// What a call asked the person, OpenCode's permission request, and how they answered. The host raises and
/// settles the ask; the loop carries it into the recorded call and never acts on it.
/// </summary>
/// <param name="RequestId">The ask's id.</param>
/// <param name="Permission">The permission asked for.</param>
/// <param name="Patterns">What the call acts on.</param>
/// <param name="Title">The action as a person reads it.</param>
/// <param name="Summary">The sentence the person decided on; null when the tool gave none.</param>
/// <param name="Edits">What the call would edit, shown as a diff; null when it edits no text.</param>
/// <param name="Reply"><c>once</c>, <c>always</c> or <c>reject</c>; <see cref="Here"/> for a call the conversation's own rules allowed without asking.</param>
/// <param name="Message">What the person wrote with a rejection; null when nothing.</param>
/// <param name="Source">The surface the person answered from, as they read it; null when the answer named none.</param>
/// <param name="RepliedAt">When the answer arrived; null on a call the conversation's rules allowed or one answered before the field.</param>
public sealed record ToolPermission(
    string RequestId,
    string Permission,
    IReadOnlyList<string> Patterns,
    string Title,
    string? Summary,
    IReadOnlyList<ChangeEdit>? Edits,
    string Reply,
    string? Message = null,
    string? Source = null,
    DateTimeOffset? RepliedAt = null)
{
    /// <summary>The reply of a call the conversation's own rules allowed, which nobody was asked about.</summary>
    public const string Here = "here";

    /// <summary>The reply of a call the person said no to.</summary>
    public const string Rejected = "reject";
}

/// <summary>An allow rule a person saved by answering an ask <c>always</c>.</summary>
/// <param name="Id">The approval's id.</param>
/// <param name="Permission">The permission it allows.</param>
/// <param name="Pattern">What it allows it on.</param>
/// <param name="Title">The title of the ask it was saved from.</param>
/// <param name="CreatedAt">When it was saved.</param>
public sealed record Approval(string Id, string Permission, string Pattern, string Title, DateTimeOffset CreatedAt);
