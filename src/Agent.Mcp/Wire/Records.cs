using System.Text.Json;
using System.Text.Json.Serialization;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Mcp;

/// <summary>
/// The agent's settings, in <c>com.thekrystalship/agent</c>. Every field absent means the harness's own default.
/// </summary>
public sealed record AgentSettings
{
    /// <summary>The most model requests one turn makes, the last with tools disabled; absent: unlimited.</summary>
    public int? Steps { get; init; }

    /// <summary>The share of <see cref="Steps"/> at which the model is told once how many it used, strictly between 0 and 1.</summary>
    public double? BudgetWarningRatio { get; init; }

    /// <summary>The agent's default permission rules, with <c>title</c> for the rules a conversation may set for itself.</summary>
    public PermissionRule[]? Permissions { get; init; }

    /// <summary>The rules a turn nobody started also runs under.</summary>
    public PermissionRule[]? Unattended { get; init; }

    /// <summary>The groups of base person fields the agent reads besides <c>core</c>.</summary>
    public string[]? PersonGroups { get; init; }

    /// <summary>The agent's own person fields, read by it alone.</summary>
    public PersonField[]? PersonFields { get; init; }

    /// <summary>
    /// Where the agent's files stand in the file space the model reads, set by <see cref="AgentMcpOptions.AddAgentFiles{T}"/>;
    /// absent mounts none.
    /// </summary>
    public AgentMount? Mount { get; init; }
}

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

    /// <summary>Whether the tool is reached through a skill that lists it: its first call before it is brought in is refused once, naming the skill.</summary>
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

/// <summary>The body of a protected resource's metadata document (RFC 9728), as far as the harness reads it.</summary>
public sealed record ProtectedResourceDocument
{
    [JsonPropertyName("resource")]
    public string Resource { get; init; } = "";

    [JsonPropertyName("authorization_servers")]
    public string[] AuthorizationServers { get; init; } = [];

    [JsonPropertyName("bearer_methods_supported")]
    public string[] BearerMethodsSupported { get; init; } = ["header"];
}
