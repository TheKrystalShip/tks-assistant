namespace TheKrystalShip.Agent.Contracts;

// A turn seen from a person's other surfaces. The person's event stream carries a turn's start and end, so a
// second tab or device learns that one is running (or waiting behind another), and the routes below let it
// list the person's turns and follow one frame by frame with the turn's own stream.

/// <summary>How a turn ended, in <see cref="TurnEndedEvent.Outcome"/>.</summary>
public static class TurnEndOutcomes
{
    /// <summary>It ended with a reply (or with questions put to the person).</summary>
    public const string Ok = "ok";

    /// <summary>It failed.</summary>
    public const string Error = "error";

    /// <summary>It was cancelled, whether it was running or still waiting.</summary>
    public const string Cancelled = "cancelled";

    /// <summary>It was cut off by a tool call that got no answer, on a profile that interrupts (<c>toolTimeout</c>), and ends unfinished.</summary>
    public const string Interrupted = "interrupted";
}

/// <summary>Where a turn stands, in <see cref="RunningTurn.State"/>.</summary>
public static class TurnStates
{
    /// <summary>Waiting behind another turn of its conversation.</summary>
    public const string Queued = "queued";

    /// <summary>Being answered.</summary>
    public const string Running = "running";
}

/// <summary>
/// <c>turn.started</c> on a person's event stream — a turn of theirs was opened. A surface that did not
/// open it follows it through <c>GET /people/{subject}/turns/{turnId}/events</c>.
/// </summary>
public sealed record TurnStartedEvent : HarnessFrame
{
    public override string Type => FrameTypes.TurnStarted;

    /// <summary>The plugin's id for the conversation.</summary>
    public string ConversationId { get; set; } = "";

    /// <summary>The turn's id: what its stream is attached by.</summary>
    public string TurnId { get; set; } = "";

    /// <summary>What the person wrote, with their answers to questions rendered into it as the model reads them.</summary>
    public string Prompt { get; set; } = "";

    /// <summary>The display name of whoever opened the turn.</summary>
    public string StartedBy { get; set; } = "";

    /// <summary>When the turn was opened.</summary>
    public DateTimeOffset StartedAt { get; set; }

    /// <summary>
    /// The turn directly ahead of this one in the conversation, when another is running or waiting; absent
    /// when this one runs at once. This turn begins when that one ends.
    /// </summary>
    public string? QueuedBehind { get; set; }
}

/// <summary><c>turn.ended</c> on a person's event stream — a turn of theirs finished, failed or was cancelled.</summary>
public sealed record TurnEndedEvent : HarnessFrame
{
    public override string Type => FrameTypes.TurnEnded;

    public string ConversationId { get; set; } = "";

    public string TurnId { get; set; } = "";

    /// <summary>One of <see cref="TurnEndOutcomes"/>.</summary>
    public string Outcome { get; set; } = "";
}

/// <summary>A turn of a person that has not ended.</summary>
public sealed record RunningTurn
{
    public string TurnId { get; set; } = "";

    public string ConversationId { get; set; } = "";

    public string Prompt { get; set; } = "";

    public string StartedBy { get; set; } = "";

    public DateTimeOffset StartedAt { get; set; }

    /// <summary>One of <see cref="TurnStates"/>.</summary>
    public string State { get; set; } = "";

    /// <summary>The turn directly ahead of it when it was opened; absent if none was.</summary>
    public string? QueuedBehind { get; set; }
}

/// <summary>The answer to <c>GET /people/{subject}/turns</c>: the person's turns that have not ended, oldest first.</summary>
public sealed record RunningTurns
{
    public IReadOnlyList<RunningTurn> Turns { get; set; } = [];
}
