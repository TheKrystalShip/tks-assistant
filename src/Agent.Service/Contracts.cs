using TheKrystalShip.Agent.Commands;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Agent.Service;

/// <summary>The headers this package reads.</summary>
public static class AssistantHeaders
{
    /// <summary>
    /// The header a surface names its own event stream with, so the changes it causes come back stamped
    /// and it can skip re-applying what it already did. Optional: a caller that sends none is simply not
    /// distinguished from any other.
    /// </summary>
    public const string Origin = "X-Assistant-Origin";
}

/// <summary>A tool parameter, as returned by <c>GET /tools</c>.</summary>
public sealed record ToolParameterDto(
    string Name,
    string Description,
    bool Required,
    string Type,
    IReadOnlyList<string>? AllowedValues = null);

/// <summary>A tool definition, as returned by <c>GET /tools</c>.</summary>
public sealed record ToolDto(
    string Name,
    string Description,
    IReadOnlyList<ToolParameterDto> Parameters)
{
    /// <summary>A definition as the model is offered it, in the shape a surface lists.</summary>
    public static ToolDto From(LlmToolDefinition definition) => new(
        definition.Name,
        definition.Description,
        [.. definition.Parameters.Select(p => new ToolParameterDto(
            p.Name, p.Description, p.Required, p.Type, p.AllowedValues))]);
}

/// <summary>An option of a chat command, as returned by <c>GET /commands</c>.</summary>
public sealed record CommandOptionDto(
    string Name,
    string? Description,
    string Type,
    bool Required,
    bool Autocomplete,
    IReadOnlyList<string>? Values = null);

/// <summary>
/// A chat command the caller may type, as returned by <c>GET /commands</c>. Only commands this caller
/// can actually run appear — a command whose action they do not hold is absent, not listed and refused.
/// </summary>
public sealed record CommandDto(
    string Name,
    string Description,
    bool Mutates,
    IReadOnlyList<CommandOptionDto> Options,
    string Action)
{
    public static CommandDto From(ChatCommand command) => new(
        command.Name,
        command.Description,
        command.Mutates,
        [.. command.Options.Select(o => new CommandOptionDto(
            o.Name, o.Description, o.Type, o.Required, o.Autocomplete, o.Values))],
        command.Action);
}

/// <summary>
/// The body of <c>POST /commands/{name}</c>: which conversation the command applies to, and the
/// command's own argument when it takes one.
/// </summary>
/// <param name="ConversationId">
/// The per-chat id the command acts on. Null means the caller's bare conversation, the same default a
/// turn without one gets.
/// </param>
/// <param name="Argument">
/// The command's single argument — <c>on</c>/<c>off</c> for a switch. Absent on a switch means toggle.
/// </param>
public sealed record CommandRequest(string? ConversationId = null, string? Argument = null);

/// <summary>
/// What running a chat command produced. <see cref="Message"/> is always present — the one line a
/// surface puts in the transcript to say what happened — and the rest are the command's own result,
/// absent on the commands that do not produce one.
/// </summary>
/// <param name="Command">The command that ran, so a client can route the result without tracking the request.</param>
/// <param name="Message">What happened, in the assistant's words. Always present.</param>
/// <param name="ConversationId">The conversation <c>/new</c> started.</param>
/// <param name="State">The state a switch now stands at, after <c>/think</c> or a host's own switch.</param>
/// <param name="Compaction">What <c>/compact</c> did.</param>
/// <param name="Commands">The catalog, from <c>/help</c>.</param>
/// <param name="Tools">What the assistant can do, from <c>/tools</c>.</param>
/// <param name="Memories">What the assistant has written down, from <c>/memory</c>.</param>
/// <param name="Conversation">
/// The conversation <c>/new</c> started, as the host's conversation listing states it. A client adopts
/// this row rather than composing one: a fresh chat has a name, and it is the host's to give.
/// </param>
public sealed record CommandResultDto(
    string Command,
    string Message,
    string? ConversationId = null,
    bool? State = null,
    CompactionResultDto? Compaction = null,
    IReadOnlyList<CommandDto>? Commands = null,
    IReadOnlyList<ToolDto>? Tools = null,
    IReadOnlyList<MemoryDto>? Memories = null,
    object? Conversation = null);

/// <summary>
/// What <c>/compact</c> did. <see cref="Compacted"/> is false when there was nothing worth compacting,
/// in which case the history was left untouched and <see cref="MessagesCompacted"/> is 0 and
/// <see cref="Summary"/> empty. Non-destructive either way — compaction appends a checkpoint and changes
/// only what the model replays, never what history shows.
/// </summary>
public sealed record CompactionResultDto(
    bool Compacted,
    int MessagesCompacted,
    string Summary);

/// <summary>One thing the assistant remembers about the caller, as a surface shows it.</summary>
/// <param name="Key">
/// Its stable slug — what <c>PUT /memories/{key}</c> and <c>DELETE /memories/{key}</c> name. It is the
/// whole update mechanism, so a surface offering a rename is offering a write plus a forget.
/// </param>
/// <param name="Summary">The line injected into every turn.</param>
/// <param name="Body">The detail, read on demand; empty when the summary said everything.</param>
/// <param name="WrittenAt">
/// When it was written. Shown rather than hidden: a memory is something the assistant was told, and how
/// long ago is the only thing that says how much weight it still carries.
/// </param>
/// <param name="Source">
/// Who put the sentence there: <c>you</c> for one a person wrote or rewrote by hand, <c>conversation</c>
/// for one the assistant drew out of a chat. Derived from <see cref="MemoryRecord.Origin"/> rather than
/// carrying it: the origin holds an owner key, which a surface has no reason to print.
/// </param>
/// <param name="Consumer">
/// The product that wrote it. A person's memory is shared by every product, so a surface says which one
/// a note came from.
/// </param>
public sealed record MemoryDto(
    string Key,
    string Summary,
    string Body,
    DateTimeOffset WrittenAt,
    string Source,
    string Consumer)
{
    public static MemoryDto From(MemoryRecord memory) =>
        new(memory.Key, memory.Summary, memory.Body, memory.WrittenAt,
            memory.Origin is null ? "you" : "conversation", memory.Consumer);
}

/// <summary>
/// The body of <c>PUT /memories/{key}</c> — what a person wants remembered, in the two parts the store
/// keeps them in. The key rides the path, and the owner is derived server-side.
/// </summary>
/// <param name="Summary">Required. The one line that reaches every later turn.</param>
/// <param name="Body">The detail, read only when something asks for it. Omitted means none.</param>
public sealed record MemoryWriteRequest(string? Summary = null, string? Body = null);

/// <summary>
/// What a memory may weigh, from <c>GET /memories/limits</c>. An editor reads its counters from here
/// rather than restating them, because a client cannot know when a host re-tunes them.
/// </summary>
public sealed record MemoryLimitsDto(int MaxPerOwner, int MaxSummaryLength, int MaxBodyLength);

/// <summary>
/// The application server key a browser subscribes against, and whether this host would send anything.
/// </summary>
/// <remarks>
/// <see cref="Enabled"/> is here so a settings screen can say "the operator has this switched off"
/// rather than offering a toggle that silently achieves nothing. The key is returned either way — it is
/// public by definition, and a browser that already subscribed still needs it to compare against.
/// </remarks>
public sealed record PushKeyResponse(string PublicKey, bool Enabled);

/// <summary>A browser registering itself, in the shape <c>PushSubscription.toJSON()</c> produces.</summary>
public sealed record PushSubscribeRequest(string? Endpoint, string? P256dh, string? Auth);

/// <summary>A browser asking to be forgotten.</summary>
public sealed record PushUnsubscribeRequest(string? Endpoint);

/// <summary>
/// The caller's registered endpoints, so a browser can tell whether the one it holds is known here.
/// </summary>
/// <remarks>
/// An endpoint is not a secret and is already held by the browser being told about it — but it is also
/// the only thing a settings screen can match on, since a browser knows its own subscription and nothing
/// about anyone's other devices.
/// </remarks>
public sealed record PushDevicesResponse(IReadOnlyList<string> Endpoints);

/// <summary>What a notification's button did.</summary>
/// <remarks>
/// Always <c>200</c>, including when the handle was refused. The caller is a service worker with no user
/// in front of it and no retry that could help: every outcome here is final and is something to say, so
/// it is said in the body rather than as a status a worker would have to translate. It never
/// distinguishes an unknown handle from an expired or already-used one — a caller learns there is
/// nothing to act on, never which.
/// </remarks>
public sealed record PushActionResponse(bool Ok, string Message);
