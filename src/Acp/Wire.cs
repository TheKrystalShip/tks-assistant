using System.Text.Json.Serialization;

namespace TheKrystalShip.Acp;

// The shapes of the Agent Client Protocol, version 2, that this adapter reads and writes. A field it does not read is not
// declared, and is skipped. The protocol's own documentation is the authority: https://agentclientprotocol.com/protocol/v2.

// ---- JSON-RPC ---------------------------------------------------------------------------------

internal static class ErrorCodes
{
    public const int ParseError = -32700;
    public const int InvalidRequest = -32600;
    public const int MethodNotFound = -32601;
    public const int InvalidParams = -32602;
    public const int InternalError = -32603;
    public const int Cancelled = -32800;
    public const int NotFound = -32002;
    public const int UnsupportedVersion = -32022;
}

/// <summary>What every message is read as first: enough to tell a request, a notification and an answer apart.</summary>
internal sealed record Envelope(string? Jsonrpc, RequestId Id, string? Method);

/// <summary>A message read again for its parameters, once its method is known.</summary>
internal sealed record Incoming<T>(T? Params) where T : class;

/// <summary>The client's answer to a request of ours. An answer that is an error has no result.</summary>
internal sealed record IncomingResult<T>(T? Result) where T : class;

internal sealed record Outgoing<T>(string Method, T Params)
{
    public string Jsonrpc => "2.0";

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public RequestId Id { get; init; }
}

internal sealed record Answer<T>(RequestId Id, T Result)
{
    public string Jsonrpc => "2.0";
}

internal sealed record Failure(RequestId Id, RpcError Error)
{
    public string Jsonrpc => "2.0";
}

internal sealed record RpcError(int Code, string Message, ErrorData? Data = null);

/// <summary>What an error says beside its code: the session it names, or the versions that are spoken.</summary>
internal sealed record ErrorData(string? SessionId = null, long? Requested = null, IReadOnlyList<int>? Supported = null);

internal sealed record Empty;

// ---- the start of a connection ----------------------------------------------------------------

internal sealed record VersionParams(long? ProtocolVersion);

internal sealed record ClientParams(Implementation? Info);

internal sealed record Implementation(string? Name, string? Title, string? Version);

internal sealed record InitializeResult(int ProtocolVersion, Implementation Info, AgentCapabilities Capabilities);

internal sealed record AgentCapabilities(Empty Session);

// ---- sessions ---------------------------------------------------------------------------------

/// <summary>The parameters of <c>session/new</c> and <c>session/resume</c>.</summary>
internal sealed record SetupParams(
    string? SessionId, string? Cwd, IReadOnlyList<Unsupported>? McpServers, Unsupported? SystemPrompt, ReplayFrom? ReplayFrom);

/// <summary>Something the adapter does not offer: only that it was sent matters.</summary>
internal sealed record Unsupported;

internal sealed record ReplayFrom(string? Type);

internal sealed record NewSessionResult(string SessionId);

internal sealed record ListParams(string? Cwd, string? Cursor);

internal sealed record SessionInfo(string SessionId, string Cwd, string? Title, DateTimeOffset UpdatedAt);

internal sealed record ListResult(IReadOnlyList<SessionInfo> Sessions);

internal sealed record SessionParams(string? SessionId);

internal sealed record CancelRequestParams(RequestId RequestId);

internal sealed record PromptParams(string? SessionId, IReadOnlyList<ContentBlock>? Prompt, string? IdempotencyKey);

internal sealed record PromptResult(string MessageId);

/// <summary>A piece of a message. A kind that is not declared here cannot be read, and refuses the request that holds it.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(TextBlock), "text")]
[JsonDerivedType(typeof(LinkBlock), "resource_link")]
internal abstract record ContentBlock;

internal sealed record TextBlock(string Text) : ContentBlock;

internal sealed record LinkBlock(string Name, string Uri) : ContentBlock;

// ---- what the adapter tells the client --------------------------------------------------------

internal sealed record UpdateParams(string SessionId, SessionUpdate Update);

[JsonPolymorphic(TypeDiscriminatorPropertyName = "sessionUpdate")]
[JsonDerivedType(typeof(UserMessage), "user_message")]
[JsonDerivedType(typeof(AgentMessage), "agent_message")]
[JsonDerivedType(typeof(AgentMessageChunk), "agent_message_chunk")]
[JsonDerivedType(typeof(AgentThought), "agent_thought")]
[JsonDerivedType(typeof(AgentThoughtChunk), "agent_thought_chunk")]
[JsonDerivedType(typeof(ToolCallUpdate), "tool_call_update")]
[JsonDerivedType(typeof(StateUpdate), "state_update")]
[JsonDerivedType(typeof(UsageUpdate), "usage_update")]
[JsonDerivedType(typeof(SessionInfoUpdate), "session_info_update")]
[JsonDerivedType(typeof(ReplayComplete), "replay_complete")]
internal abstract record SessionUpdate;

internal sealed record UserMessage(string MessageId, IReadOnlyList<ContentBlock> Content) : SessionUpdate;

/// <summary>The whole of a message of the assistant, in place of what the client holds of it.</summary>
internal sealed record AgentMessage(string MessageId, IReadOnlyList<ContentBlock> Content) : SessionUpdate;

internal sealed record AgentMessageChunk(string MessageId, ContentBlock Content) : SessionUpdate;

internal sealed record AgentThought(string MessageId, IReadOnlyList<ContentBlock> Content) : SessionUpdate;

internal sealed record AgentThoughtChunk(string MessageId, ContentBlock Content) : SessionUpdate;

/// <summary>What changed of a tool call; what is null stays as it was.</summary>
internal sealed record ToolCallUpdate(
    string ToolCallId, string? Name = null, string? Title = null, string? Kind = null, string? Status = null,
    IReadOnlyList<ToolContent>? Content = null) : SessionUpdate;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(ToolText), "content")]
[JsonDerivedType(typeof(ToolDiff), "diff")]
internal abstract record ToolContent;

internal sealed record ToolText(ContentBlock Content) : ToolContent;

/// <summary>What a call changes in files.</summary>
internal sealed record ToolDiff(IReadOnlyList<DiffChange> Changes, DiffPatch Patch) : ToolContent;

internal sealed record DiffChange(string Operation, string Path);

internal sealed record DiffPatch(string Text)
{
    public string Format => "git_patch";
}

internal static class ToolStatus
{
    public const string InProgress = "in_progress";
    public const string Completed = "completed";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";
}

internal sealed record StateUpdate(string State, string? StopReason = null, RpcError? Error = null) : SessionUpdate
{
    public const string Running = "running";
    public const string RequiresAction = "requires_action";
    public const string Idle = "idle";
}

internal static class StopReasons
{
    public const string EndTurn = "end_turn";
    public const string MaxTurnRequests = "max_turn_requests";
    public const string Cancelled = "cancelled";
    public const string Error = "error";
}

internal sealed record UsageUpdate(int Used, int Size) : SessionUpdate;

internal sealed record SessionInfoUpdate(string Title, DateTimeOffset UpdatedAt) : SessionUpdate;

internal sealed record ReplayComplete : SessionUpdate;

// ---- permission -------------------------------------------------------------------------------

internal sealed record PermissionParams(string SessionId, string Title, string? Description, ToolCallSubject Subject, IReadOnlyList<PermissionOption> Options);

internal sealed record ToolCallSubject(SubjectCall ToolCall)
{
    public string Type => "tool_call";
}

internal sealed record SubjectCall(string ToolCallId, IReadOnlyList<ToolContent>? Content = null);

internal sealed record PermissionOption(string OptionId, string Name, string Kind);

internal sealed record PermissionResult(PermissionOutcome? Outcome);

internal sealed record PermissionOutcome(string? Outcome, string? OptionId);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    AllowOutOfOrderMetadataProperties = true)]
[JsonSerializable(typeof(Envelope))]
[JsonSerializable(typeof(Failure))]
[JsonSerializable(typeof(Incoming<VersionParams>))]
[JsonSerializable(typeof(Incoming<ClientParams>))]
[JsonSerializable(typeof(Incoming<SetupParams>))]
[JsonSerializable(typeof(Incoming<ListParams>))]
[JsonSerializable(typeof(Incoming<SessionParams>))]
[JsonSerializable(typeof(Incoming<CancelRequestParams>))]
[JsonSerializable(typeof(Incoming<PromptParams>))]
[JsonSerializable(typeof(IncomingResult<PermissionResult>))]
[JsonSerializable(typeof(Answer<InitializeResult>))]
[JsonSerializable(typeof(Answer<NewSessionResult>))]
[JsonSerializable(typeof(Answer<ListResult>))]
[JsonSerializable(typeof(Answer<PromptResult>))]
[JsonSerializable(typeof(Answer<Empty>))]
[JsonSerializable(typeof(Outgoing<UpdateParams>))]
[JsonSerializable(typeof(Outgoing<PermissionParams>))]
[JsonSerializable(typeof(Outgoing<CancelRequestParams>))]
internal sealed partial class AcpJsonContext : JsonSerializerContext;
