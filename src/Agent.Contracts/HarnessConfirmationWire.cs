namespace TheKrystalShip.Agent.Contracts;

// Changes and the per-person event stream. A change is an action a tool already took that has a clean undo,
// which the person may undo later: what reverses it is a payload the harness stores with the conversation,
// so it outlives the plugin, and it never expires. They follow the compatibility rule of PluginProfile.
// docs/harness-protocol.md is the prose.

/// <summary>The kinds of held entry, as <see cref="PendingConfirmation.Kind"/> names them.</summary>
public static class ConfirmationKinds
{
    /// <summary>An action already taken, which the person keeps or undoes.</summary>
    public const string Change = "change";

    /// <summary>Whether <paramref name="kind"/> is a change the person keeps or undoes.</summary>
    public static bool IsKeepable(string? kind) => kind is Change;
}

/// <summary>The ways a change ends, as <see cref="ConfirmationResolution.Status"/> names them.</summary>
public static class ConfirmationStatuses
{
    /// <summary>The person undid it and the undo failed; the resolution's result says how.</summary>
    public const string Failed = "failed";

    /// <summary>The person kept it.</summary>
    public const string Kept = "kept";

    /// <summary>The person undid it and it was reversed.</summary>
    public const string Undone = "undone";

    /// <summary>Every status a resolution may carry.</summary>
    public static IReadOnlyList<string> All { get; } = [Failed, Kept, Undone];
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

/// <summary>How a change ended.</summary>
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
/// A change a tool made, which the person may undo. The harness records the descriptor and its payload with
/// the call that made it; the plugin reverses it from the payload when the person undoes it.
/// </summary>
public sealed record PendingConfirmation
{
    /// <summary>Names the change. Single-use and unguessable.</summary>
    public string Handle { get; set; } = "";

    /// <summary>
    /// <see cref="ConfirmationKinds.Change"/>, an action already taken whose undo is held. A record may hold
    /// a kind this contract does not name, which a reader shows as ended.
    /// </summary>
    public string? Kind { get; set; }

    /// <summary>Whether this is a change the person keeps or undoes.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsChange => ConfirmationKinds.IsKeepable(Kind);

    /// <summary>What a change edited, for a surface to show as a diff; absent on one that edited no text.</summary>
    public IReadOnlyList<ChangeEdit>? Edits { get; set; }

    /// <summary>
    /// The plugin's own record of how to reverse a change, opaque JSON stored with the
    /// conversation and handed back to the plugin when the person decides. Never shown to the model or to a
    /// person's surface.
    /// </summary>
    public System.Text.Json.JsonElement? Payload { get; set; }

    /// <summary>What the action does, as every surface names it: <c>restart</c>, <c>back up</c>.</summary>
    public string Verb { get; set; } = "";

    /// <summary>What the action is about: the question a surface asks reads "Verb Subject?".</summary>
    public string Subject { get; set; } = "";

    /// <summary>What the outcome names.</summary>
    public string Target { get; set; } = "";

    /// <summary>A sentence saying what was done.</summary>
    public string Summary { get; set; } = "";

    /// <summary>The latest representable time: a change never lapses.</summary>
    public DateTimeOffset ExpiresAt { get; set; }

    /// <summary>How the change ended; absent while it waits, and absent on a descriptor a plugin posts.</summary>
    public ConfirmationResolution? Resolution { get; set; }
}

/// <summary>A change of a conversation the person has not decided yet, with the call that made it.</summary>
public sealed record HeldChange
{
    /// <summary>The tool whose call made it, which reverses it.</summary>
    public string Tool { get; set; } = "";

    /// <summary>
    /// The conversation that holds the call, which is the one a decision on it is addressed to: the
    /// asked conversation's own id, or the id of the conversation a branch inherited it from.
    /// </summary>
    public string ConversationId { get; set; } = "";

    /// <summary>The descriptor, payload included.</summary>
    public PendingConfirmation Confirmation { get; set; } = new();
}

/// <summary>The answer of <c>GET /people/{subject}/conversations/{id}/changes</c>: the undecided changes, oldest first.</summary>
public sealed record HeldChanges
{
    public IReadOnlyList<HeldChange> Changes { get; set; } = [];
}

/// <summary>The decisions a person makes on a change, as <see cref="ConfirmationOutcomePost.Decision"/> names them.</summary>
public static class ConfirmationDecisions
{
    /// <summary>The person keeps the change.</summary>
    public const string Keep = "keep";

    /// <summary>The person undoes the change: the harness calls its undo on the agent's server as them.</summary>
    public const string Undo = "undo";

    /// <summary>Every decision.</summary>
    public static IReadOnlyList<string> All { get; } = [Keep, Undo];
}

/// <summary>
/// The body of the request that decides a change, or records how an app embedding the harness decided it.
/// </summary>
public sealed record ConfirmationOutcomePost
{
    /// <summary>
    /// One of <see cref="ConfirmationDecisions"/>: the harness acts on the person's decision and answers the
    /// resolution. Absent, <see cref="Status"/> records an outcome the caller already brought about.
    /// </summary>
    public string? Decision { get; set; }

    /// <summary>The deciding person's IANA time zone, which an undo runs in; blank is UTC.</summary>
    public string? TimeZone { get; set; }

    /// <summary>One of <see cref="ConfirmationStatuses"/>; read only when <see cref="Decision"/> is absent.</summary>
    public string Status { get; set; } = "";

    /// <summary>What running the action came to; absent when it never ran.</summary>
    public string? Result { get; set; }
}

/// <summary>
/// <c>tool.confirmation</c> — a tool made a change the person may undo. Follows the
/// call's <c>tool.success</c>, and is the frame a plugin turns into the change its person is shown.
/// </summary>
public sealed record ToolConfirmationFrame : HarnessFrame
{
    public override string Type => FrameTypes.ToolConfirmation;

    /// <summary>The call that made it.</summary>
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

    /// <summary>The person gave the conversation a name, or took it back.</summary>
    public const string Named = "named";

    /// <summary>A verdict on a turn was left or withdrawn.</summary>
    public const string Feedback = "feedback";

    /// <summary>A memory review of the conversation wrote something, so it holds a <c>review</c> history entry.</summary>
    public const string Reviewed = "reviewed";

    /// <summary>The conversation was taken back to an earlier turn, so its history lost the turns after the cut.</summary>
    public const string Rewound = "rewound";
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

    /// <summary>The mode it is in, one of <see cref="ConversationModes"/>; absent for an agent that offers none.</summary>
    public string? Mode { get; set; }
}

/// <summary><c>confirmation.pending</c> — a change waits on the person's decision, in the named conversation.</summary>
public sealed record ConfirmationPendingEvent : HarnessFrame
{
    public override string Type => FrameTypes.ConfirmationPending;

    public string ConversationId { get; set; } = "";

    public PendingConfirmation Confirmation { get; set; } = new();
}

/// <summary><c>confirmation.resolved</c> — a change was kept or undone.</summary>
public sealed record ConfirmationResolvedEvent : HarnessFrame
{
    public override string Type => FrameTypes.ConfirmationResolved;

    public string ConversationId { get; set; } = "";

    /// <summary>The change's handle.</summary>
    public string Handle { get; set; } = "";

    public ConfirmationResolution Resolution { get; set; } = new();
}
