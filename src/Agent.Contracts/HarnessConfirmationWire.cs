namespace TheKrystalShip.Agent.Contracts;

// Proposals and the per-person event stream. A proposal is an action a plugin's tool staged and left
// waiting on a person: the plugin holds the action, the harness records that it was proposed and how it
// ended. They follow the compatibility rule of PluginProfile. docs/harness-protocol.md is the prose.

/// <summary>The ways a proposal ends, as <see cref="ConfirmationResolution.Status"/> names them.</summary>
public static class ConfirmationStatuses
{
    /// <summary>The person confirmed it and it ran; the resolution's result says what came of it.</summary>
    public const string Confirmed = "confirmed";

    /// <summary>The person turned it down.</summary>
    public const string Declined = "declined";

    /// <summary>It lapsed with nobody deciding.</summary>
    public const string Expired = "expired";

    /// <summary>The person confirmed it and running it failed; the resolution's result says how.</summary>
    public const string Failed = "failed";

    /// <summary>Every status a resolution may carry.</summary>
    public static IReadOnlyList<string> All { get; } = [Confirmed, Declined, Expired, Failed];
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
