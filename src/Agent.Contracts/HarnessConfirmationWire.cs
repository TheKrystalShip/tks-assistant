namespace TheKrystalShip.Agent.Contracts;

// Proposals, changes and the per-person event stream. A proposal is an action a plugin's tool staged and
// left waiting on a person: the plugin holds the action, the harness records that it was proposed and how
// it ended. A change is an action a tool already took that has a clean undo, which the person keeps or
// undoes; an edit is a setting or file edit not yet written, which the person keeps (it is written then) or
// undoes (it never is). A change or edit never expires, and what applies or reverses it is a payload the
// harness stores with the conversation, so it outlives the plugin. They follow the compatibility rule of
// PluginProfile. docs/harness-protocol.md is the prose.

/// <summary>The kinds of held entry, as <see cref="PendingConfirmation.Kind"/> names them.</summary>
public static class ConfirmationKinds
{
    /// <summary>An action that runs only once the person confirms it.</summary>
    public const string Proposal = "proposal";

    /// <summary>An action already taken, which the person keeps or undoes.</summary>
    public const string Change = "change";

    /// <summary>A setting or file edit not yet written: the person keeps it, and it is written, or undoes it.</summary>
    public const string Edit = "edit";

    /// <summary>Whether <paramref name="kind"/> is one the person keeps or undoes, rather than a proposal.</summary>
    public static bool IsKeepable(string? kind) => kind is Change or Edit;
}

/// <summary>The ways a proposal ends, as <see cref="ConfirmationResolution.Status"/> names them.</summary>
public static class ConfirmationStatuses
{
    /// <summary>The person confirmed it and it ran; the resolution's result says what came of it.</summary>
    public const string Confirmed = "confirmed";

    /// <summary>The person turned it down.</summary>
    public const string Declined = "declined";

    /// <summary>It lapsed with nobody deciding.</summary>
    public const string Expired = "expired";

    /// <summary>
    /// The person confirmed it and running it failed, or undid a change and the undo failed; the
    /// resolution's result says how.
    /// </summary>
    public const string Failed = "failed";

    /// <summary>A change the person kept, or an edit they kept and that was written.</summary>
    public const string Kept = "kept";

    /// <summary>A change the person undid and that was reversed, or an edit they undid, which was never written.</summary>
    public const string Undone = "undone";

    /// <summary>Every status a resolution may carry.</summary>
    public static IReadOnlyList<string> All { get; } = [Confirmed, Declined, Expired, Failed, Kept, Undone];
}

/// <summary>
/// One thing a change edited, as the person is shown it: the whole text before and after, from which a
/// surface draws a diff with line numbers.
/// </summary>
public sealed record ChangeEdit
{
    /// <summary>The most characters <see cref="Before"/> or <see cref="After"/> may hold.</summary>
    public const int MaxText = 256 * 1024;

    /// <summary>What was edited: for a game server, the file relative to the server's directory.</summary>
    public string Path { get; set; } = "";

    /// <summary>The text before the change.</summary>
    public string Before { get; set; } = "";

    /// <summary>The text after the change.</summary>
    public string After { get; set; } = "";

    /// <summary>
    /// The line number of the first line of <see cref="Before"/> and of <see cref="After"/>, when they
    /// are a region cut from a longer text; absent means they start at line 1.
    /// </summary>
    public int? StartLine { get; set; }
}

/// <summary>How a proposal ended.</summary>
public sealed record ConfirmationResolution
{
    /// <summary>One of <see cref="ConfirmationStatuses"/>.</summary>
    public string Status { get; set; } = "";

    /// <summary>What running it came to, in the words the person was given; absent when it never ran.</summary>
    public string? Result { get; set; }

    /// <summary>When it ended.</summary>
    public DateTimeOffset At { get; set; }
}

/// <summary>
/// An action a tool proposed and left waiting on a person. The plugin holds the action and redeems the
/// handle; the harness records the descriptor with the call that proposed it and never sees the action.
/// </summary>
public sealed record PendingConfirmation
{
    /// <summary>Names the held action at the plugin. Single-use and unguessable.</summary>
    public string Handle { get; set; } = "";

    /// <summary>
    /// <see cref="ConfirmationKinds.Proposal"/>, an action waiting to run, or
    /// <see cref="ConfirmationKinds.Change"/>, one already taken whose undo is held. Absent reads as a
    /// proposal.
    /// </summary>
    public string? Kind { get; set; }

    /// <summary>Whether the person keeps or undoes this (a change or an edit) rather than confirming it.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsChange => ConfirmationKinds.IsKeepable(Kind);

    /// <summary>What a change or edit edited, for a surface to show as a diff; absent on a proposal and on one that edited no text.</summary>
    public IReadOnlyList<ChangeEdit>? Edits { get; set; }

    /// <summary>
    /// The plugin's own record of how to write an edit or reverse a change, opaque JSON stored with the
    /// conversation and handed back to the plugin when the person decides. Never shown to the model or to a
    /// person's surface.
    /// </summary>
    public System.Text.Json.JsonElement? Payload { get; set; }

    /// <summary>What the action does, as every surface names it: <c>restart</c>, <c>back up</c>.</summary>
    public string Verb { get; set; } = "";

    /// <summary>What the action is about: the question a surface asks reads "Verb Subject?".</summary>
    public string Subject { get; set; } = "";

    /// <summary>What the outcome names once the action has run.</summary>
    public string Target { get; set; } = "";

    /// <summary>A sentence a person decides on.</summary>
    public string Summary { get; set; } = "";

    /// <summary>When the proposal lapses.</summary>
    public DateTimeOffset ExpiresAt { get; set; }

    /// <summary>How the proposal ended; absent while it waits, and absent on a descriptor a plugin posts.</summary>
    public ConfirmationResolution? Resolution { get; set; }
}

/// <summary>A change or edit of a conversation the person has not decided yet, with the call that made it.</summary>
public sealed record HeldChange
{
    /// <summary>The tool whose call made it, which writes or reverses it.</summary>
    public string Tool { get; set; } = "";

    /// <summary>
    /// The conversation that holds the call, which is the one a decision on it is addressed to: the
    /// asked conversation's own id, or the id of the conversation a branch inherited it from.
    /// </summary>
    public string ConversationId { get; set; } = "";

    /// <summary>The descriptor, payload included.</summary>
    public PendingConfirmation Confirmation { get; set; } = new();
}

/// <summary>The answer of <c>GET /people/{subject}/conversations/{id}/changes</c>: the undecided changes and edits, oldest first.</summary>
public sealed record HeldChanges
{
    public IReadOnlyList<HeldChange> Changes { get; set; } = [];
}

/// <summary>The body of the request that records how a proposal ended.</summary>
public sealed record ConfirmationOutcomePost
{
    /// <summary>One of <see cref="ConfirmationStatuses"/>.</summary>
    public string Status { get; set; } = "";

    /// <summary>What running the action came to; absent when it never ran.</summary>
    public string? Result { get; set; }
}

/// <summary>
/// <c>tool.confirmation</c> — a tool proposed an action and left it waiting on the person. Follows the
/// call's <c>tool.success</c>, and is the frame a plugin turns into the proposal its person is shown.
/// </summary>
public sealed record ToolConfirmationFrame : HarnessFrame
{
    public override string Type => FrameTypes.ToolConfirmation;

    /// <summary>The call that proposed it.</summary>
    public string CallId { get; set; } = "";

    public string Tool { get; set; } = "";

    public PendingConfirmation Confirmation { get; set; } = new();
}

/// <summary><c>conversation.started</c> — a conversation exists and is listable.</summary>
public sealed record ConversationStartedEvent : HarnessFrame
{
    public override string Type => FrameTypes.ConversationStarted;

    public string ConversationId { get; set; } = "";

    /// <summary>The conversation this one was branched from; absent when it is not a branch.</summary>
    public BranchOrigin? BranchedFrom { get; set; }
}

/// <summary>What changed in a <see cref="ConversationUpdatedEvent"/>.</summary>
public static class ConversationChanges
{
    /// <summary>A turn was recorded; the title, the turn count and the activity time may all have moved.</summary>
    public const string Turn = "turn";

    /// <summary>A compaction checkpoint was written.</summary>
    public const string Compacted = "compacted";

    /// <summary>A verdict on a turn was left or withdrawn.</summary>
    public const string Feedback = "feedback";
}

/// <summary>
/// <c>conversation.updated</c> — the conversation's log grew or changed. A reader re-reads the
/// conversation, or the list, to see how; the event carries no content.
/// </summary>
public sealed record ConversationUpdatedEvent : HarnessFrame
{
    public override string Type => FrameTypes.ConversationUpdated;

    public string ConversationId { get; set; } = "";

    /// <summary>One of <see cref="ConversationChanges"/>.</summary>
    public string Change { get; set; } = "";
}

/// <summary><c>conversation.deleted</c> — a conversation was hidden and leaves the list.</summary>
public sealed record ConversationDeletedEvent : HarnessFrame
{
    public override string Type => FrameTypes.ConversationDeleted;

    public string ConversationId { get; set; } = "";
}

/// <summary><c>conversation.switches</c> — where a conversation's switches now stand, resolved as the list resolves them.</summary>
public sealed record ConversationSwitchesEvent : HarnessFrame
{
    public override string Type => FrameTypes.ConversationSwitches;

    public string ConversationId { get; set; } = "";

    /// <summary>Whether the conversation's next turn reasons first.</summary>
    public bool Think { get; set; }
}

/// <summary><c>confirmation.pending</c> — a proposal is waiting on the person, in the named conversation.</summary>
public sealed record ConfirmationPendingEvent : HarnessFrame
{
    public override string Type => FrameTypes.ConfirmationPending;

    public string ConversationId { get; set; } = "";

    public PendingConfirmation Confirmation { get; set; } = new();
}

/// <summary><c>confirmation.resolved</c> — a proposal ended.</summary>
public sealed record ConfirmationResolvedEvent : HarnessFrame
{
    public override string Type => FrameTypes.ConfirmationResolved;

    public string ConversationId { get; set; } = "";

    /// <summary>The proposal's handle.</summary>
    public string Handle { get; set; } = "";

    public ConfirmationResolution Resolution { get; set; } = new();
}
