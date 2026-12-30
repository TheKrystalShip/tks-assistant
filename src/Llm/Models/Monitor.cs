using System.Text.Json;
using System.Text.Json.Serialization;

namespace TheKrystalShip.Llm.Models;

/// <summary>What a monitor watches, as <see cref="MonitorRecord.Source"/> names it.</summary>
public static class MonitorSources
{
    /// <summary>A time: once, or again on an interval or a cron.</summary>
    public const string Clock = "clock";

    /// <summary>One of the agent's read tools, called again and again until its result meets the condition.</summary>
    public const string Poll = "poll";

    /// <summary>An event type the agent's server offers.</summary>
    public const string Event = "event";

    /// <summary>
    /// Work one of the agent's tools began, which the harness follows without being asked: <see cref="MonitorRecord.Target"/>
    /// and <see cref="MonitorRecord.Arguments"/> are the call that reads how it stands, from what the conversation was last told.
    /// </summary>
    public const string Work = "work";
}

/// <summary>When a polled tool's result wakes the conversation, as <see cref="MonitorRecord.On"/> names it.</summary>
public static class MonitorConditions
{
    /// <summary>The result matches the pattern.</summary>
    public const string Match = "match";

    /// <summary>The result does not match the pattern.</summary>
    public const string NoMatch = "no-match";

    /// <summary>The result differs from the one before it.</summary>
    public const string Change = "change";

    /// <summary>The tool says that what its result shows is over (<see cref="MonitorRecord.Progress"/>). No condition a model writes.</summary>
    public const string Over = "over";

    /// <summary>Every condition a model may write, in the order the tool's definition lists them.</summary>
    public static IReadOnlyList<string> All { get; } = [Match, NoMatch, Change];
}

/// <summary>What came of a monitor's run, as <see cref="MonitorRun.Outcome"/> names it.</summary>
public static class MonitorOutcomes
{
    /// <summary>Its condition held, or its time came: a wake was put in the conversation's inbox.</summary>
    public const string Woke = "woke";

    /// <summary>Its time ran out before its condition held; a once monitor's wake says so.</summary>
    public const string Expired = "expired";

    /// <summary>A poll or an event read failed; the monitor goes on.</summary>
    public const string Failed = "failed";

    /// <summary>The monitor stopped: by the person, the assistant, or the server.</summary>
    public const string Stopped = "stopped";
}

/// <summary>What came of one run of a monitor that a person reads: a wake, an end, a failure.</summary>
/// <param name="At">When it happened.</param>
/// <param name="Outcome">One of <see cref="MonitorOutcomes"/>.</param>
/// <param name="Detail">What a person reads of it.</param>
public sealed record MonitorRun(DateTimeOffset At, string Outcome, string? Detail);

/// <summary>
/// News of followed work in front of the model in a turn that has not ended yet. When the turn ends the news is told, and the
/// work is read from <see cref="Tool"/> and <see cref="Arguments"/> on.
/// </summary>
/// <param name="MessageId">The message whose turn shows it.</param>
/// <param name="Tool">The read that goes on after what is shown.</param>
/// <param name="Arguments">That read's arguments.</param>
/// <param name="Tell">Whether it is news the person is to hear.</param>
/// <param name="Over">Whether the work has ended with it.</param>
public sealed record WorkShown(string MessageId, string Tool, JsonElement Arguments, bool Tell, bool Over);

/// <summary>How far what a poll reads is, as its tool said it.</summary>
/// <param name="Name">What it is, as a person knows it.</param>
/// <param name="Kind">What sort of thing it is.</param>
/// <param name="Detail">How it stands, in a few words.</param>
/// <param name="Percent">How much of it is done, of a hundred; null where the whole is not known.</param>
/// <param name="State">Whether it goes on, stands still, is over or lost.</param>
/// <param name="Place">Where what came of it is; null where there is none.</param>
/// <param name="Happens">It is something that happens, and nothing that goes on until it is over.</param>
public sealed record MonitorProgress(string Name, string Kind, string Detail, int? Percent, string State, string? Place, bool Happens = false);

/// <summary>One occurrence of an event, as a wake quotes it.</summary>
/// <param name="At">When it happened.</param>
/// <param name="Data">What the server reported, as JSON.</param>
public sealed record QuotedEvent(DateTimeOffset At, string Data);

/// <summary>What a wake of an event monitor tells: the occurrences it quotes, and how many there are with those it only counts.</summary>
/// <param name="MessageId">The wake's message id.</param>
/// <param name="Events">The occurrences quoted, oldest first.</param>
/// <param name="Count">Every occurrence the wake stands for.</param>
/// <param name="Last">When the newest of them happened.</param>
public sealed record EventWake(string MessageId, IReadOnlyList<QuotedEvent> Events, int Count, DateTimeOffset Last)
{
    /// <summary>How many occurrences the wake only counts; null when it quotes them all.</summary>
    [JsonIgnore]
    public int? Unread => Count > Events.Count ? Count - Events.Count : null;
}

/// <summary>
/// A monitor of a conversation, as the harness keeps it: what it watches (a time, a read tool's result or an event type),
/// when that wakes the conversation, and how long it stands. The harness runs it without the model and puts a wake in the
/// conversation's inbox when it fires; the wake's turn runs unattended. The record is replaced as the monitor runs: its
/// next due time, the last result it read and what came of its runs change.
/// </summary>
public sealed record MonitorRecord
{
    /// <summary>Its id, unique under the agent.</summary>
    public required string Id { get; init; }

    /// <summary>The agent whose conversation it wakes.</summary>
    public required string Plugin { get; init; }

    /// <summary>The person whose conversation it is; every poll runs as them.</summary>
    public required string Subject { get; init; }

    public string DisplayName { get; init; } = "";

    /// <summary>The conversation it wakes.</summary>
    public required string ConversationId { get; init; }

    /// <summary>The IANA zone of the person when they made it; a clock's times of day are read in it.</summary>
    public string Zone { get; init; } = "UTC";

    /// <summary>What a person reads of it: <c>valheim is ready</c>.</summary>
    public string Description { get; init; } = "";

    /// <summary>What the wake asks the assistant to do; empty for the description alone.</summary>
    public string Prompt { get; init; } = "";

    /// <summary>The person's message it was made for, cut to <see cref="AskedChars"/>; empty when none is known.</summary>
    public string Asked { get; init; } = "";

    /// <summary>When the person asked for it; null for a record kept without.</summary>
    public DateTimeOffset? AskedAt { get; init; }

    /// <summary>One of <see cref="MonitorSources"/>.</summary>
    public required string Source { get; init; }

    /// <summary>A clock's kind, one of <see cref="ClockKinds"/>.</summary>
    public string? ClockKind { get; init; }

    /// <summary>A clock's first time.</summary>
    public DateTimeOffset? ClockAt { get; init; }

    /// <summary>The interval of a clock of kind <see cref="ClockKinds.Every"/>.</summary>
    public int? EverySeconds { get; init; }

    /// <summary>The five-field cron of a clock of kind <see cref="ClockKinds.Cron"/>.</summary>
    public string? Cron { get; init; }

    /// <summary>The read tool a poll calls, or the event type an event monitor follows.</summary>
    public string? Target { get; init; }

    /// <summary>The tool's arguments, or the event type's filter.</summary>
    public JsonElement Arguments { get; init; }

    /// <summary>The case-insensitive regular expression a result or an occurrence is matched against; null when none.</summary>
    public string? Matches { get; init; }

    /// <summary>One of <see cref="MonitorConditions"/>, for a poll.</summary>
    public string On { get; init; } = MonitorConditions.Match;

    /// <summary>Whether it ends after its first wake.</summary>
    public bool Once { get; init; }

    /// <summary>When it ends whatever happens; null when it stands until it is stopped.</summary>
    public DateTimeOffset? EndsAt { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>When it is next due: a clock's time, a poll's next call, an event monitor's next read; null when it is over.</summary>
    public DateTimeOffset? NextAt { get; init; }

    /// <summary>Until when a poll handed to the host is waited on before it is handed out again.</summary>
    public DateTimeOffset? PollingUntil { get; init; }

    /// <summary>The last result a poll read, cut to <see cref="KeptChars"/>.</summary>
    public string? LastResult { get; init; }

    /// <summary>How far what it waits for was then; null for a tool that does not say.</summary>
    public MonitorProgress? Progress { get; init; }

    /// <summary>When a poll last read its tool.</summary>
    public DateTimeOffset? LastCheckAt { get; init; }

    /// <summary>How many times a poll has read its tool.</summary>
    public int Checks { get; init; }

    /// <summary>How many wakes it has put in its conversation's inbox; <see cref="Runs"/> keeps the latest alone.</summary>
    public int Wakes { get; init; }

    /// <summary>The message id of the latest wake held for followed work.</summary>
    public string? WakeId { get; init; }

    /// <summary>
    /// What an event monitor's latest wake tells, which occurrences found while it still waits in the inbox are joined to; null
    /// before its first.
    /// </summary>
    public EventWake? Told { get; init; }

    /// <summary>The news of followed work a turn is telling now; null when none is.</summary>
    public WorkShown? Shown { get; init; }

    /// <summary>How many turns in a row failed while telling the news that stands.</summary>
    public int Untold { get; init; }

    /// <summary>The event server's cursor after the last read.</summary>
    public string? Cursor { get; init; }

    /// <summary>The ids of the latest occurrences delivered, which a repeat is dropped against; oldest first.</summary>
    public IReadOnlyList<string> Seen { get; init; } = [];

    /// <summary>When it ended; null while it stands.</summary>
    public DateTimeOffset? EndedAt { get; init; }

    /// <summary>Why it ended, as a person reads it: <c>woke</c>, <c>expired</c>, <c>stopped by the person</c>.</summary>
    public string? EndedBecause { get; init; }

    /// <summary>What came of its notable runs, oldest first.</summary>
    public IReadOnlyList<MonitorRun> Runs { get; init; } = [];

    /// <summary>The most characters of a result a monitor keeps and quotes.</summary>
    public const int ResultChars = 4000;

    /// <summary>The most characters of the person's message a monitor keeps.</summary>
    public const int AskedChars = 600;

    /// <summary>The most characters of a result a monitor keeps, which the next look is compared with.</summary>
    public const int KeptChars = 32_000;
}

/// <summary>What a monitor's time is, as <see cref="MonitorRecord.ClockKind"/> names it.</summary>
public static class ClockKinds
{
    /// <summary>Once, at <see cref="MonitorRecord.ClockAt"/>.</summary>
    public const string Once = "once";

    /// <summary>Every <see cref="MonitorRecord.EverySeconds"/>, from <see cref="MonitorRecord.ClockAt"/>.</summary>
    public const string Every = "every";

    /// <summary>On <see cref="MonitorRecord.Cron"/>, read in the monitor's zone.</summary>
    public const string Cron = "cron";
}
