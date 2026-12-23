namespace TheKrystalShip.Agent.Contracts;

// Monitors: the model makes and stops its conversation's own with monitor; a monitor watches a read tool's result, an
// event type or a time, and wakes its conversation, unattended, when that happens. The person lists and stops them.
// docs/harness-protocol.md, "Monitors", is the prose.

/// <summary>A monitor of a conversation, as a surface shows it: the card under the answer that made it, and its lists.</summary>
public sealed record MonitorInfo
{
    public string Id { get; set; } = "";

    /// <summary>The plugin's id for the conversation it wakes.</summary>
    public string ConversationId { get; set; } = "";

    /// <summary>A short name a person reads: <c>Ketchup ready</c>.</summary>
    public string Description { get; set; } = "";

    /// <summary>What the assistant meant to do once it happened; empty when it gave nothing.</summary>
    public string Prompt { get; set; } = "";

    /// <summary><c>clock</c>, <c>poll</c> (a read tool's result), <c>event</c>, or <c>work</c> (work a tool began, which the harness follows unasked).</summary>
    public string Source { get; set; } = "";

    /// <summary>What it watches, in the words the assistant's reminder uses.</summary>
    public string Watches { get; set; } = "";

    /// <summary>The read tool a poll calls or the event type it follows; absent for a time.</summary>
    public string? Target { get; set; }

    /// <summary>The arguments the tool is called with or the event is narrowed by, each value as text; absent when none.</summary>
    public IReadOnlyDictionary<string, string>? Arguments { get; set; }

    /// <summary>The text it waits for in the result or the event, as the assistant wrote it; absent when any change wakes it.</summary>
    public string? Until { get; set; }

    /// <summary>For a poll: <c>match</c>, <c>no-match</c> or <c>change</c>; absent otherwise.</summary>
    public string? On { get; set; }

    /// <summary>For a time: when it comes, in words, in its time zone (<c>Once, at 7:35 PM</c>); absent otherwise.</summary>
    public string? When { get; set; }

    /// <summary>Whether it ends on its first wake.</summary>
    public bool Once { get; set; }

    /// <summary>When it ends on its own if nothing happens; absent when it does not.</summary>
    public DateTimeOffset? EndsAt { get; set; }

    /// <summary>When it next looks or comes due; absent once it has ended.</summary>
    public DateTimeOffset? NextAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>When it ended; absent while it stands.</summary>
    public DateTimeOffset? EndedAt { get; set; }

    /// <summary>
    /// Why it ended: <c>woke</c> (it fired), <c>expired</c> (its time ran out), or <c>stopped by the person</c>,
    /// <c>stopped by the assistant</c>, <c>stopped by the server</c>; absent while it stands.
    /// </summary>
    public string? EndedBecause { get; set; }

    /// <summary>How many times a poll has called its tool.</summary>
    public int Checks { get; set; }

    /// <summary>The last time a poll called its tool, and what it showed; absent before the first.</summary>
    public MonitorCheckInfo? LastCheck { get; set; }

    /// <summary>What came of its wakes, ends and failed reads, oldest first; the latest twenty.</summary>
    public IReadOnlyList<MonitorRunInfo> Runs { get; set; } = [];
}

/// <summary>A poll's last call of its tool.</summary>
public sealed record MonitorCheckInfo
{
    public DateTimeOffset At { get; set; }

    /// <summary>The first line of what the tool answered, or of why the call failed.</summary>
    public string Saw { get; set; } = "";

    /// <summary>Whether the call failed; the monitor goes on.</summary>
    public bool Failed { get; set; }
}

/// <summary>What came of one moment of a monitor.</summary>
public sealed record MonitorRunInfo
{
    public DateTimeOffset At { get; set; }

    /// <summary><c>woke</c>, <c>expired</c>, <c>failed</c> or <c>stopped</c>.</summary>
    public string Outcome { get; set; } = "";

    /// <summary>What a person reads of it: why it fired, why a read failed, who stopped it.</summary>
    public string? Detail { get; set; }
}

/// <summary>
/// The answer of <c>GET /people/{subject}/conversations/{id}/monitors</c> (the conversation's, ended ones included) and
/// <c>GET /people/{subject}/monitors</c> (every standing one of the person's, then those that ended in the last day).
/// </summary>
public sealed record MonitorList
{
    public IReadOnlyList<MonitorInfo> Monitors { get; set; } = [];
}

/// <summary><c>monitors.updated</c> — on a person's event stream: a conversation's monitors changed, looked, fired or ended.</summary>
public sealed record MonitorsUpdatedEvent : HarnessFrame
{
    public override string Type => FrameTypes.MonitorsUpdated;

    public string ConversationId { get; set; } = "";

    /// <summary>The conversation's monitors as they now stand, ended ones included.</summary>
    public IReadOnlyList<MonitorInfo> Monitors { get; set; } = [];
}
