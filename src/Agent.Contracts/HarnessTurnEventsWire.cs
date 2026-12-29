using System.Text.Json;

namespace TheKrystalShip.Agent.Contracts;

// A turn seen from a person's other surfaces. Who follows the person is told of a turn's start and end, so a
// second tab or device learns that one is running (or waiting behind another), and shows it by opening its conversation.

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
/// <c>turn.started</c> of a person — a turn of theirs was opened. A surface that did not
/// open it is told what it says once it has the conversation open.
/// </summary>
public sealed record TurnStartedEvent : PersonEvent
{
    /// <summary>The plugin's id for the conversation.</summary>
    public string ConversationId { get; set; } = "";

    /// <summary>The turn's id: what it is followed by.</summary>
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

    /// <summary>True on a turn nobody started, which runs unattended; absent on one a person started.</summary>
    public bool? Unattended { get; set; }

    /// <summary>What started the turn when it was not the person: a monitor's wake. Absent on a person's message.</summary>
    public InputSource? Source { get; set; }
}

/// <summary><c>turn.ended</c> of a person — a turn of theirs finished, failed or was cancelled.</summary>
public sealed record TurnEndedEvent : PersonEvent
{
    public string ConversationId { get; set; } = "";

    public string TurnId { get; set; } = "";

    /// <summary>One of <see cref="TurnEndOutcomes"/>.</summary>
    public string Outcome { get; set; } = "";

    /// <summary>
    /// True on a turn nobody started whose whole reply was <c>[SILENT]</c>: it has nothing to tell the person, so nothing
    /// notifies them of it. Absent otherwise.
    /// </summary>
    public bool? Silent { get; set; }

    /// <summary>
    /// When a notification of this turn's end may be sent: the end of the person's quiet hours, on a turn nobody started that
    /// ended inside them. Absent when it may be sent now.
    /// </summary>
    public DateTimeOffset? NotifyAfter { get; set; }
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

    /// <summary>True on a turn nobody started, which runs unattended; absent on one a person started.</summary>
    public bool? Unattended { get; set; }

    /// <summary>What started the turn when it was not the person; absent on a person's message.</summary>
    public InputSource? Source { get; set; }
}

/// <summary>A turn of the plugin's that is running or waiting at the harness, which the plugin reads to run its tools.</summary>
public sealed record WorkTurn
{
    public string TurnId { get; set; } = "";

    /// <summary>The person the turn acts for.</summary>
    public string Subject { get; set; } = "";

    public string DisplayName { get; set; } = "";

    public string ConversationId { get; set; } = "";

    /// <summary>The hash of the profile the turn runs under.</summary>
    public string ProfileHash { get; set; } = "";
}

/// <summary>A conversation whose newest turn this harness started and left unfinished, for the plugin to resume.</summary>
public sealed record UnfinishedWork
{
    /// <summary>The person the conversation belongs to.</summary>
    public string Subject { get; set; } = "";

    /// <summary>What the person is called, as the turn's head recorded it; absent when it recorded none.</summary>
    public string? DisplayName { get; set; }

    public string ConversationId { get; set; } = "";

    /// <summary>The message id the unfinished turn was started with; absent when it was started with none.</summary>
    public string? MessageId { get; set; }

    public DateTimeOffset StartedAt { get; set; }
}

/// <summary>
/// What the harness is to pick up for an agent, every person's: the agent's turns running or waiting, and the
/// conversations this harness left unfinished, which it resumes itself. An app that embeds the harness reads the same
/// list and starts the work itself.
/// </summary>
public sealed record PluginWork
{
    public IReadOnlyList<WorkTurn> Running { get; set; } = [];

    public IReadOnlyList<UnfinishedWork> Unfinished { get; set; } = [];

    /// <summary>
    /// The queued inputs whose turn is due, each the oldest of a conversation whose turn has closed to input or that
    /// nothing runs on: the plugin starts each with <see cref="TurnRequest.InputId"/>.
    /// </summary>
    public IReadOnlyList<QueuedWork> Queued { get; set; } = [];
}

/// <summary>A queued input whose turn is due, for the plugin to start.</summary>
public sealed record QueuedWork
{
    public string InputId { get; set; } = "";

    /// <summary>The person who sent it.</summary>
    public string Subject { get; set; } = "";

    public string DisplayName { get; set; } = "";

    public string ConversationId { get; set; } = "";

    /// <summary>The message id it was sent with, which its turn carries.</summary>
    public string MessageId { get; set; } = "";

    /// <summary>The hash of the profile it was sent under.</summary>
    public string ProfileHash { get; set; } = "";

    /// <summary>What put it in the inbox when it was not the person: a monitor's wake. Its turn runs unattended.</summary>
    public InputSource? Source { get; set; }
}

/// <summary>Where an input came from when a person did not send it.</summary>
public sealed record InputSource
{
    /// <summary>One of <see cref="InputSources"/>.</summary>
    public string Kind { get; set; } = "";

    /// <summary>The id of what sent it in its conversation: the monitor's. Empty on a source with <see cref="Reports"/>, which name their own.</summary>
    public string Id { get; set; } = "";

    /// <summary>
    /// Its name as a person reads it: the monitor's description. On a source with <see cref="Reports"/>, their titles
    /// joined by commas.
    /// </summary>
    public string Title { get; set; } = "";

    /// <summary>
    /// True when a person follows the work this input starts, set by a sub-agent's task and report, whose run is
    /// attended or not as the run that started the sub-agent was. Absent on every other source, whose turn runs
    /// unattended.
    /// </summary>
    public bool? Attended { get; set; }

    /// <summary>On a monitor's wake: when the person asked for what it waited for. Absent on every other source.</summary>
    public DateTimeOffset? AskedAt { get; set; }

    /// <summary>
    /// On a sub-agent's task: the prompt its parent gave it, apart from the text the model reads. Absent on every other
    /// source.
    /// </summary>
    public string? Text { get; set; }

    /// <summary>
    /// The reports it holds, oldest first: one for each sub-agent that went idle on <see cref="InputSources.SubagentReport"/>,
    /// and one for each command that ended on <see cref="InputSources.Shell"/>. An input in the inbox holds one; a turn is
    /// started by every report that waited for it. Absent on every other source.
    /// </summary>
    public IReadOnlyList<SourceReport>? Reports { get; set; }

    /// <summary>
    /// On a monitor's wake that tells more than one occurrence: how many times it fired in all. Absent on a wake for one.
    /// </summary>
    public int? Times { get; set; }

    /// <summary>
    /// Beside <c>times</c>: how many of those the wake only counts, since its quote has no room for them. The quote holds the
    /// others, oldest first, one empty line between two. Absent when it holds them all.
    /// </summary>
    public int? Unread { get; set; }
}

/// <summary>One report a turn or an input holds (<see cref="InputSource.Reports"/>), apart from the text the model reads.</summary>
public sealed record SourceReport
{
    /// <summary>The sub-agent's conversation id, or the command's id.</summary>
    public string Id { get; set; } = "";

    /// <summary>The sub-agent's description, or the command on one line.</summary>
    public string Title { get; set; } = "";

    /// <summary>
    /// How a sub-agent's run ended: <c>reported</c>, <c>partial</c>, <c>failed</c> or <c>stopped</c> of
    /// <see cref="SubagentStates"/>. Absent on a command's report.
    /// </summary>
    public string? State { get; set; }

    /// <summary>On <c>partial</c>: which limit ended the run, one of <see cref="SubagentLimits"/>.</summary>
    public string? Limit { get; set; }

    /// <summary>On <c>partial</c> with the limit <see cref="SubagentLimits.Steps"/>: how many steps the run took.</summary>
    public int? Steps { get; set; }

    /// <summary>
    /// The sub-agent's whole last answer, or what it had written when its run failed; how a command ended and its output. It holds
    /// no word that is for the model alone. Absent on a sub-agent that was stopped, or failed before it wrote anything.
    /// </summary>
    public string? Text { get; set; }

    /// <summary>On <c>failed</c>: why.</summary>
    public string? Reason { get; set; }

    /// <summary>
    /// What the person wrote to the sub-agent since its last report, each message as they wrote it. Absent when they wrote
    /// nothing.
    /// </summary>
    public IReadOnlyList<string>? Told { get; set; }
}

/// <summary>The kinds of <see cref="InputSource"/>.</summary>
public static class InputSources
{
    /// <summary>
    /// The assistant of another conversation gave a sub-agent this conversation's task: its first input, and each
    /// follow-up. <see cref="InputSource.Id"/> is the parent conversation's id.
    /// </summary>
    public const string Subagent = "subagent";

    /// <summary>
    /// Sub-agents of this conversation went idle: the reports that wake it, one for each in
    /// <see cref="InputSource.Reports"/>.
    /// </summary>
    public const string SubagentReport = "subagent-report";

    /// <summary>
    /// A monitor of the conversation fired: its condition held, its time came, or it ran out of time.
    /// <see cref="InputSource.Id"/> is the monitor's id and <see cref="InputSource.Title"/> its description.
    /// </summary>
    public const string Monitor = "monitor";

    /// <summary>
    /// Commands the conversation left in the background ended: the reports that wake it, one for each in
    /// <see cref="InputSource.Reports"/>.
    /// </summary>
    public const string Shell = "shell";

    /// <summary>
    /// Work a tool of the conversation began went on after its call, and something came of it: a part of it ended, failed or
    /// needs the person. <see cref="InputSource.Id"/> is the monitor that follows it and <see cref="InputSource.Title"/> the
    /// work's name.
    /// </summary>
    public const string Work = "work";
}

/// <summary>What a call the app made for a monitor's poll answered, as the harness weighs it.</summary>
public sealed record WorkCheckPost
{
    /// <summary>What the tool returned.</summary>
    public string Text { get; set; } = "";

    /// <summary>Whether the call failed.</summary>
    public bool IsError { get; set; }
}

/// <summary>A message a conversation's inbox holds, not yet delivered.</summary>
public sealed record PendingInput
{
    public string InputId { get; set; } = "";

    /// <summary>One of <see cref="InputDeliveries"/>.</summary>
    public string Delivery { get; set; } = "";

    /// <summary>What the person wrote, with their answers to questions rendered into it.</summary>
    public string Text { get; set; } = "";

    public string MessageId { get; set; } = "";

    /// <summary>How many files came with it.</summary>
    public int Attachments { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>What put it in the inbox when it was not the person: a monitor's wake.</summary>
    public InputSource? Source { get; set; }
}

/// <summary>
/// The answer to <c>GET /people/{subject}/conversations/{id}/inbox</c>: what the conversation's inbox holds, oldest
/// first.
/// </summary>
public sealed record ConversationInbox
{
    public IReadOnlyList<PendingInput> Inputs { get; set; } = [];
}

/// <summary>The body of <c>PATCH /people/{subject}/conversations/{id}/inbox/{inputId}</c>.</summary>
public sealed record InboxDeliveryPatch
{
    /// <summary>One of <see cref="InputDeliveries"/>.</summary>
    public string Delivery { get; set; } = "";
}

/// <summary>
/// <c>inbox.updated</c> of a person — what a conversation's inbox holds changed: an input arrived, was
/// changed between steer and queue, was cancelled or was delivered. It carries the whole inbox.
/// </summary>
public sealed record InboxUpdatedEvent : PersonEvent
{
    public string ConversationId { get; set; } = "";

    public IReadOnlyList<PendingInput> Inputs { get; set; } = [];
}

/// <summary>The person's turns that have not ended, oldest first.</summary>
public sealed record RunningTurns
{
    public IReadOnlyList<RunningTurn> Turns { get; set; } = [];
}
