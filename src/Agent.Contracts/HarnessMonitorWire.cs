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

    /// <summary>For a poll: <c>match</c>, <c>no-match</c>, <c>change</c>, or <c>over</c> for a tool that says itself when what it shows is over; absent otherwise.</summary>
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

    /// <summary>How far what it waits for is, as its tool last said; absent for a tool that does not say.</summary>
    public WatchedProgress? Progress { get; set; }

    /// <summary>What came of its wakes, ends and failed reads, oldest first; the latest twenty.</summary>
    public IReadOnlyList<MonitorRunInfo> Runs { get; set; } = [];
}

/// <summary>
/// How far something that goes on by itself is, as a read tool's result says it beside its text: a download, a render. A monitor of
/// such a call needs no pattern. It wakes the conversation once that is over, lost, or stands still.
/// </summary>
public sealed record WatchedProgress
{
    /// <summary>What it is, as a person knows it: a file's name, a game's.</summary>
    public string Name { get; set; } = "";

    /// <summary>What sort of thing it is, for the surface's icon: <c>download</c>, <c>game</c>, <c>message</c>.</summary>
    public string Kind { get; set; } = "";

    /// <summary>How it stands, in a few words: <c>Steam · 18.4 of 29.6 GB</c>.</summary>
    public string Detail { get; set; } = "";

    /// <summary>How much of it is done, of a hundred; absent where the whole is not known.</summary>
    public int? Percent { get; set; }

    /// <summary>One of <see cref="ProgressStates"/>.</summary>
    public string State { get; set; } = ProgressStates.Going;

    /// <summary>Where what came of it is, a path or an address the surface can open; absent where there is none.</summary>
    public string? Place { get; set; }

    /// <summary>
    /// The call's arguments for every look after this one, so that it stays the same thing whatever else begins or ends; absent when
    /// the call's own say that. Only in a tool's result.
    /// </summary>
    public Dictionary<string, string>? Again { get; set; }

    /// <summary>
    /// For something that happens and may happen again, a message that comes: the call's arguments for the next one after what this result told. A
    /// monitor that is to wake each time goes on with them. Absent for what is over once and for all. Only in a tool's result.
    /// </summary>
    public Dictionary<string, string>? Next { get; set; }
}

/// <summary>How something that goes on stands, as <see cref="WatchedProgress.State"/> names it.</summary>
public static class ProgressStates
{
    public const string Going = "going";

    /// <summary>It has not moved for longer than it should.</summary>
    public const string Still = "still";

    public const string Over = "over";

    /// <summary>It ended another way: it was cancelled, or its program is gone.</summary>
    public const string Lost = "lost";

    /// <summary>Whether nothing more comes of it.</summary>
    public static bool Ends(string state) => state is Over or Lost;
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

/// <summary><c>monitors.updated</c> — of a person: a conversation's monitors changed, looked, fired or ended.</summary>
public sealed record MonitorsUpdatedEvent : PersonEvent
{
    public string ConversationId { get; set; } = "";

    /// <summary>The conversation's monitors as they now stand, ended ones included.</summary>
    public IReadOnlyList<MonitorInfo> Monitors { get; set; } = [];
}
