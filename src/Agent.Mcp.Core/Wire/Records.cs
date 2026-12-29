using System.Text.Json;
using System.Text.Json.Serialization;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Mcp;

/// <summary>
/// How the harness runs a tool, in <c>com.thekrystalship/tool</c>. A field at its default means "as before" and is
/// still written, so the harness never infers a value.
/// </summary>
public sealed record ToolSettings
{
    /// <summary><c>read</c>, <c>search</c>, <c>fetch</c>, <c>write</c> or <c>reversible</c>.</summary>
    public string Class { get; init; } = ToolClasses.Read;

    /// <summary>A pattern filled from the arguments that titles one call on a person's surface; absent: the tool's name.</summary>
    public string? CallTitle { get; init; }

    /// <summary>Whether a call may run beside others of its round.</summary>
    public bool Parallel { get; init; } = true;

    /// <summary>Whether a call may run again when the harness cannot tell whether it ran.</summary>
    public bool Replay { get; init; } = true;

    /// <summary>The most characters of a result the model reads; absent: the harness's.</summary>
    public int? ResultLimit { get; init; }

    /// <summary>How long a call may go without an answer or a progress notification; absent: the harness's.</summary>
    public int? TimeoutSeconds { get; init; }

    /// <summary>Whether the tool is reached through a skill that lists it: its first call before it is brought in loads the skill, and one that changes something runs when it is made again.</summary>
    public bool Deferred { get; init; }

    /// <summary>Whether the tool is a poller whose unchanged answer is no loop.</summary>
    public bool Repeatable { get; init; }

    /// <summary>Whether a failure is a finding, never a reason for the loop guard to stop.</summary>
    public bool FailureTolerant { get; init; }

    /// <summary>Whether the tool is never offered to the model, as an undo tool is.</summary>
    public bool Hidden { get; init; }
}

/// <summary>The classes of a tool, as <see cref="ToolSettings.Class"/> writes them.</summary>
public static class ToolClasses
{
    public const string Read = "read";
    public const string Search = "search";
    public const string Fetch = "fetch";
    public const string Write = "write";
    public const string Reversible = "reversible";
}

/// <summary>The provenance the harness sends with every call, in <c>com.thekrystalship/call</c>.</summary>
public sealed record CallMeta
{
    /// <summary>The conversation the call belongs to.</summary>
    public string ConversationId { get; init; } = "";

    /// <summary>The turn the call belongs to.</summary>
    public string TurnId { get; init; } = "";

    /// <summary>The call, as the conversation records it.</summary>
    public string CallId { get; init; } = "";

    /// <summary>Whether a person started the turn; false for a run nobody started.</summary>
    public bool Attended { get; init; } = true;

    /// <summary>The person's IANA time zone for the turn.</summary>
    public string TimeZone { get; init; } = "";

    /// <summary>
    /// When the turn began: when its message was taken, and for a turn picked up after a restart, when it first began.
    /// Null from a client that does not say.
    /// </summary>
    public DateTimeOffset? TurnStartedAt { get; init; }

    /// <summary>
    /// On a turn nobody started, when the person asked for what woke it: the message their monitor was made for. Null when no person
    /// asked, and on a turn they started.
    /// </summary>
    public DateTimeOffset? AskedAt { get; init; }
}

/// <summary>A turn that called an agent of this machine has ended, however it did: what <see cref="McpKeys.TurnEnded"/> carries.</summary>
public sealed record TurnEnded
{
    /// <summary>The conversation the turn belongs to.</summary>
    public string ConversationId { get; init; } = "";

    /// <summary>The turn, as its calls named it (<see cref="CallMeta.TurnId"/>).</summary>
    public string TurnId { get; init; } = "";
}

/// <summary>What only the person's surface reads of a result, in <c>com.thekrystalship/result</c>.</summary>
public sealed record ResultMeta
{
    /// <summary>A structured result the person's surface draws, opaque JSON.</summary>
    public JsonElement? Card { get; init; }

    /// <summary>One line the surface shows beside the call for what came of it.</summary>
    public string? Outcome { get; init; }

    /// <summary>Whether the turn ends after this call's round.</summary>
    public bool? Terminate { get; init; }

    /// <summary>The change the call made.</summary>
    public Change? Change { get; init; }

    /// <summary>The agent's reference notes the harness puts after the result's text.</summary>
    public KnowledgeReference? Knowledge { get; init; }

    /// <summary>Whether the failure is a refusal on a rule (the person may not do it), which the harness does not count as a failure of the tool.</summary>
    public bool? Refused { get; init; }

    /// <summary>
    /// The seconds within which what the result shows under way is over, or has gone wrong: a server that is starting. A monitor of the call
    /// that was given no length watches so long.
    /// </summary>
    public int? OverWithin { get; init; }

    /// <summary>How far what the result shows is. A monitor of the call wakes the conversation once it is over, with no pattern.</summary>
    public WatchedProgress? Progress { get; init; }

    /// <summary>
    /// Work the call began that goes on after it, which the harness follows and reports to the conversation. On the answer of
    /// the work's own read, how it stands.
    /// </summary>
    public OngoingWork? Work { get; init; }

    /// <summary>The helper the harness starts on a job.</summary>
    public HelperStart? Helper { get; init; }
}

/// <summary>A job for one of the agent's helpers (<see cref="AgentHelper"/>), which the harness starts as a sub-agent of the conversation.</summary>
public sealed record HelperStart
{
    /// <summary>The helper's name.</summary>
    public string Name { get; init; } = "";

    /// <summary>What a person reads of the job, three to five words.</summary>
    public string Description { get; init; } = "";

    /// <summary>The job. The harness puts what the person wrote in the conversation under it, word for word.</summary>
    public string Prompt { get; init; } = "";
}

/// <summary>
/// Work that goes on after the call that began it: a run of steps, an import, a server that starts. The harness makes
/// <see cref="Read"/> again and again, as the person and without the model, until the work is over, and wakes the conversation
/// with the answer's text when it brings news.
/// </summary>
public sealed record OngoingWork
{
    /// <summary>The work's own id. Calls of one conversation that name the same id are followed as one piece of work.</summary>
    public string Id { get; init; } = "";

    /// <summary>What a person reads of it.</summary>
    public string Title { get; init; } = "";

    /// <summary>
    /// The call that answers how the work stands, whole, as the text of its result, with what ended since this read was given
    /// marked in it. The answer carries the work again, its read moved on past what it told.
    /// </summary>
    public WorkRead Read { get; init; } = new();

    /// <summary>What happened since this read was given: one of <see cref="WorkNews"/>; absent when nothing did.</summary>
    public string? News { get; init; }

    /// <summary>
    /// Whether the work has ended and is read no more. Over with no <see cref="News"/> is work the person stopped or deleted,
    /// which wakes nobody.
    /// </summary>
    public bool? Over { get; init; }

    /// <summary>In how many seconds reading it again is worth it; absent: the harness's own pace.</summary>
    public int? NextSeconds { get; init; }
}

/// <summary>The call that reads how work stands: a hidden read tool and its flat arguments.</summary>
public sealed record WorkRead
{
    /// <summary>The tool's name.</summary>
    public string Tool { get; init; } = "";

    /// <summary>The tool's arguments: which work, and from where on what ended is news.</summary>
    public Dictionary<string, JsonElement> Arguments { get; init; } = [];
}

/// <summary>What a read of <see cref="OngoingWork"/> found new.</summary>
public static class WorkNews
{
    /// <summary>A part of it ended well, the rest goes on by itself, and nothing is needed of anyone.</summary>
    public const string Step = "step";

    /// <summary>Something the person is to hear: it finished, a part of it failed, or it needs them.</summary>
    public const string Tell = "tell";
}

/// <summary>
/// A subject of the agent's reference notes, which the harness keeps and the agent cannot read: the harness puts the
/// subject's confirmed sections after the result's text, in their groups and the order they were written.
/// </summary>
public sealed record KnowledgeReference
{
    /// <summary>The subject, as the notes name it (a game's name).</summary>
    public string Subject { get; init; } = "";

    /// <summary>The kind of notes wanted, such as <c>trouble</c>: the sections of that kind and those of none; null for all.</summary>
    public string? About { get; init; }

    /// <summary>Texts replaced in the notes, each key by its value: a placeholder the notes write and what it is for this call.</summary>
    public IReadOnlyDictionary<string, string>? Replace { get; init; }

    /// <summary>What the harness puts in the notes' place when the subject has none.</summary>
    public string? Missing { get; init; }
}

/// <summary>A change with a clean undo, in <see cref="ResultMeta.Change"/>.</summary>
public sealed record Change
{
    /// <summary>What the change did, as every surface names it: <c>start</c>, <c>back up</c>.</summary>
    public string Verb { get; init; } = "";

    /// <summary>What it changed.</summary>
    public string Subject { get; init; } = "";

    /// <summary>What the outcome names; absent: <see cref="Subject"/>.</summary>
    public string? Target { get; init; }

    /// <summary>A sentence in the past tense saying what was done.</summary>
    public string Summary { get; init; } = "";

    /// <summary>What it edited, each the whole text before and after.</summary>
    public ChangeEdit[]? Edits { get; init; }

    /// <summary>The call that reverses it.</summary>
    public UndoCall Undo { get; init; } = new();
}

/// <summary>The call that reverses a change: a hidden tool and its flat arguments.</summary>
public sealed record UndoCall
{
    /// <summary>The undo tool's name.</summary>
    public string Tool { get; init; } = "";

    /// <summary>The undo tool's arguments.</summary>
    public Dictionary<string, JsonElement> Arguments { get; init; } = [];
}

/// <summary>One ask or question answered earlier in a call, kept in the sealed request state.</summary>
public sealed record AnsweredInput
{
    /// <summary>The input request's key in its round.</summary>
    public string Key { get; init; } = "";

    /// <summary>How the person answered: <c>accept</c>, <c>decline</c> or <c>cancel</c>.</summary>
    public string Action { get; init; } = "cancel";

    /// <summary>What an accepted answer holds: for an ask its <c>reply</c>, for a question each property's value.</summary>
    public Dictionary<string, JsonElement>? Content { get; init; }

    /// <summary>
    /// For an ask, the lowercase hex SHA-256 of the content the person was shown (<see cref="AskContent"/>); null for a
    /// question. An answer holds only for an ask of the same content.
    /// </summary>
    public string? AskDigest { get; init; }
}

/// <summary>What a permission ask shows the person, which an answer is bound to: everything of it but its notification.</summary>
public sealed record AskContent
{
    public string Permission { get; init; } = "";

    public string[] Patterns { get; init; } = [];

    public string[] Always { get; init; } = [];

    public string Title { get; init; } = "";

    public string? Summary { get; init; }

    public ChangeEdit[]? Edits { get; init; }
}

/// <summary>What the server seals into the request state of an input-required result.</summary>
public sealed record RequestState
{
    /// <summary>The person's subject.</summary>
    public string Subject { get; init; } = "";

    /// <summary>The tool's name.</summary>
    public string Tool { get; init; } = "";

    /// <summary>The lowercase hex SHA-256 of the call's canonical arguments.</summary>
    public string ArgumentsHash { get; init; } = "";

    /// <summary>The asks and questions already answered in this call, in order.</summary>
    public AnsweredInput[] Answers { get; init; } = [];

    /// <summary>The key of the input request this state was sealed with, which the next round answers.</summary>
    public string PendingKey { get; init; } = "";

    /// <summary>The <see cref="AnsweredInput.AskDigest"/> of the pending input request when it is an ask; null for a question.</summary>
    public string? PendingDigest { get; init; }

    /// <summary>When the state stops being usable.</summary>
    public DateTimeOffset ExpiresAt { get; init; }
}

/// <summary>The replies a person's ask may be answered with, as the harness protocol names them.</summary>
public enum AskReply
{
    /// <summary>Allow this call.</summary>
    Once,

    /// <summary>Allow this call and save the ask's patterns as the person's approval.</summary>
    Always,

    /// <summary>Refuse this call.</summary>
    Reject,
}
