using System.Text.Json;
using System.Text.Json.Serialization;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Harness.Acp;

// The shapes of the Agent Client Protocol, version 2, that the harness reads and writes. A field it does not read is not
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
internal sealed record ErrorData(string? SessionId = null, long? Requested = null, IReadOnlyList<int>? Supported = null)
{
    /// <summary>The status and code of a refusal, as the front's routes answer it, for a surface of ours.</summary>
    public int? Status { get; init; }
    public string? Code { get; init; }
}

internal sealed record Empty;

// ---- the start of a connection ----------------------------------------------------------------

internal sealed record VersionParams(long? ProtocolVersion);

internal sealed record ClientParams(Implementation? Info, ClientCapabilities? Capabilities);

/// <summary>What the client can do, as far as the harness uses it.</summary>
internal sealed record ClientCapabilities(ElicitationCapabilities? Elicitation);

internal sealed record ElicitationCapabilities(Unsupported? Form);

internal sealed record Implementation(string? Name, string? Title, string? Version);

internal sealed record InitializeResult(int ProtocolVersion, Implementation Info, AgentCapabilities Capabilities);

internal sealed record AgentCapabilities(SessionCapabilities Session);

internal sealed record SessionCapabilities(PromptCapabilities Prompt, Empty? Delete = null, Empty? Options = null, Empty? Title = null);

/// <summary>What a message may carry beside words and links.</summary>
internal sealed record PromptCapabilities(Empty? Image, Empty? EmbeddedContext);

// ---- sessions ---------------------------------------------------------------------------------

/// <summary>The parameters of <c>session/new</c> and <c>session/resume</c>.</summary>
internal sealed record SetupParams(
    string? SessionId, string? Cwd, IReadOnlyList<Unsupported>? McpServers, Unsupported? SystemPrompt, ReplayFrom? ReplayFrom,
    IReadOnlyList<SetConfigParams>? ConfigOptions);

/// <summary>Something of which only that it was sent matters.</summary>
internal sealed record Unsupported;

internal sealed record ReplayFrom(string? Type);

internal sealed record NewSessionResult(string SessionId, IReadOnlyList<ConfigOption> ConfigOptions);

/// <summary>The settings of a session as they stand: what a resumed session and a changed setting are answered with.</summary>
internal sealed record ConfigResult(IReadOnlyList<ConfigOption> ConfigOptions);

/// <summary>A setting of a session.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(SwitchOption), "boolean")]
[JsonDerivedType(typeof(ListOption), "select")]
internal abstract record ConfigOption;

/// <summary>A setting that is on or off.</summary>
internal sealed record SwitchOption(string ConfigId, string Name, bool CurrentValue, string Category, string? Description = null) : ConfigOption;

/// <summary>A setting that is one of a list, by its value's id.</summary>
internal sealed record ListOption(string ConfigId, string Name, string CurrentValue, IReadOnlyList<ListValue> Options, string Category) : ConfigOption;

internal sealed record ListValue(string Value, string Name);

/// <summary>What a session would begin with.</summary>
internal sealed record OptionsResult(IReadOnlyList<ConfigOption> ConfigOptions, IReadOnlyList<AvailableCommand>? AvailableCommands = null);

/// <summary>A setting and its new value, in a session or for one that is opened.</summary>
internal sealed record SetConfigParams(string? SessionId, string? ConfigId, string? Type, SettingValue? Value);

/// <summary>A setting's value: on or off, or the id of one of a list's.</summary>
[JsonConverter(typeof(SettingValueConverter))]
internal sealed record SettingValue(bool? On, string? Choice);

internal sealed class SettingValueConverter : JsonConverter<SettingValue>
{
    public override SettingValue Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.TokenType switch
    {
        JsonTokenType.True or JsonTokenType.False => new(reader.GetBoolean(), null),
        JsonTokenType.String => new(null, reader.GetString()),
        _ => throw new JsonException("A setting's value is true, false or an id."),
    };

    public override void Write(Utf8JsonWriter writer, SettingValue value, JsonSerializerOptions options)
    {
        if (value.On is { } on)
            writer.WriteBooleanValue(on);
        else
            writer.WriteStringValue(value.Choice);
    }
}

internal sealed record ListParams(string? Cwd, string? Cursor);

internal sealed record SessionInfo(string SessionId, string Cwd, string? Title, DateTimeOffset UpdatedAt);

internal sealed record ListResult(IReadOnlyList<SessionInfo> Sessions);

internal sealed record SessionParams(string? SessionId, [property: JsonPropertyName("_meta")] Meta? Meta = null);

internal sealed record TitleParams(string? SessionId, string? Title);

internal sealed record TitleResult(string Title);

/// <summary>The parameters of <c>terminal/cancel</c> and <c>tool_call/cancel</c>, each with its own id.</summary>
internal sealed record CancelItemParams(string? SessionId, string? TerminalId, string? ToolCallId);

internal sealed record CancelRequestParams(RequestId RequestId);

internal sealed record PromptParams(
    string? SessionId, IReadOnlyList<ContentBlock>? Prompt, string? IdempotencyKey, [property: JsonPropertyName("_meta")] Meta? Meta = null);

internal sealed record PromptResult(string MessageId, [property: JsonPropertyName("_meta")] Meta? Meta = null);

/// <summary>A piece of a message. A kind that is not declared here cannot be read, and refuses the request that holds it.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(TextBlock), "text")]
[JsonDerivedType(typeof(LinkBlock), "resource_link")]
[JsonDerivedType(typeof(ImageBlock), "image")]
[JsonDerivedType(typeof(ResourceBlock), "resource")]
[JsonDerivedType(typeof(AudioBlock), "audio")]
internal abstract record ContentBlock;

internal sealed record TextBlock(string Text) : ContentBlock;

internal sealed record LinkBlock(string Name, string Uri, string? MimeType = null) : ContentBlock;

/// <summary>A picture, its bytes as base64.</summary>
internal sealed record ImageBlock(string Data, string MimeType, string? Uri = null) : ContentBlock;

/// <summary>Sound, its bytes as base64.</summary>
internal sealed record AudioBlock(string Data, string MimeType) : ContentBlock;

/// <summary>A file with what it holds.</summary>
internal sealed record ResourceBlock(EmbeddedFile Resource) : ContentBlock;

/// <summary>What a file holds: its text, or its bytes as base64.</summary>
internal sealed record EmbeddedFile(string? Uri, string? MimeType, string? Text, string? Blob);

// ---- what the client is told ----------------------------------------------------------------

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
[JsonDerivedType(typeof(CommandsUpdate), "available_commands_update")]
[JsonDerivedType(typeof(ConfigUpdate), "config_option_update")]
[JsonDerivedType(typeof(PlanUpdate), "plan_update")]
[JsonDerivedType(typeof(CompactionUpdate), "compaction_update")]
[JsonDerivedType(typeof(TerminalUpdate), "terminal_update")]
[JsonDerivedType(typeof(TerminalOutputChunk), "terminal_output_chunk")]
[JsonDerivedType(typeof(SubagentUpdate), "subagent_update")]
[JsonDerivedType(typeof(SessionMessage), "session_message")]
internal abstract record SessionUpdate;

internal sealed record UserMessage(
    string MessageId, IReadOnlyList<ContentBlock> Content, [property: JsonPropertyName("_meta")] Meta? Meta = null) : SessionUpdate;

/// <summary>The whole of a message of the assistant, in place of what the client holds of it.</summary>
internal sealed record AgentMessage(
    string MessageId, IReadOnlyList<ContentBlock> Content, [property: JsonPropertyName("_meta")] Meta? Meta = null) : SessionUpdate;

internal sealed record AgentMessageChunk(
    string MessageId, ContentBlock Content, [property: JsonPropertyName("_meta")] Meta? Meta = null) : SessionUpdate;

internal sealed record AgentThought(string MessageId, IReadOnlyList<ContentBlock> Content) : SessionUpdate;

internal sealed record AgentThoughtChunk(string MessageId, ContentBlock Content) : SessionUpdate;

/// <summary>What changed of a tool call; what is null stays as it was.</summary>
internal sealed record ToolCallUpdate(
    string ToolCallId, string? Name = null, string? Title = null, string? Kind = null, string? Status = null,
    IReadOnlyList<ToolContent>? Content = null, JsonElement? RawInput = null, string? RawOutput = null, WorkCapabilities? Capabilities = null,
    IReadOnlyList<ToolLocation>? Locations = null, [property: JsonPropertyName("_meta")] Meta? Meta = null) : SessionUpdate;

/// <summary>A file a call reads or changes.</summary>
internal sealed record ToolLocation(string Path);

/// <summary>The arguments of a call as far as they name a file.</summary>
internal sealed record FileArguments(string? Path);

/// <summary>What the client may do to something that runs. An object without <see cref="Cancel"/> takes the right to stop it back.</summary>
internal sealed record WorkCapabilities(Empty? Cancel = null)
{
    public static readonly WorkCapabilities Stoppable = new(new Empty());
    public static readonly WorkCapabilities None = new();
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(ToolText), "content")]
[JsonDerivedType(typeof(ToolDiff), "diff")]
[JsonDerivedType(typeof(ToolTerminal), "terminal")]
[JsonDerivedType(typeof(ToolSession), "session")]
internal abstract record ToolContent;

internal sealed record ToolText(ContentBlock Content) : ToolContent;

/// <summary>The command a call runs, by its terminal.</summary>
internal sealed record ToolTerminal(string TerminalId) : ToolContent;

/// <summary>The sub-agent a call gave work to, by its session.</summary>
internal sealed record ToolSession(string SessionId) : ToolContent;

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
    /// <summary>All that runs beside the turn. A session tells it with its every state.</summary>
    public IReadOnlyList<BackgroundWork>? Background { get; init; }

    [JsonPropertyName("_meta")]
    public Meta? Meta { get; init; }

    public const string Running = "running";
    public const string RequiresAction = "requires_action";
    public const string Idle = "idle";
}

/// <summary>One thing that runs beside the turn, with the id of its kind.</summary>
internal sealed record BackgroundWork(string Type, string? TerminalId = null, string? ToolCallId = null, string? SessionId = null);

/// <summary>What changed of a command's terminal; what is null stays as it was.</summary>
internal sealed record TerminalUpdate(
    string TerminalId, string? Command = null, TerminalExit? ExitStatus = null, WorkCapabilities? Capabilities = null) : SessionUpdate;

/// <summary>That a command has ended, with its exit code when it came to its own end.</summary>
internal sealed record TerminalExit(int? ExitCode);

/// <summary>What a command printed next, as base64.</summary>
internal sealed record TerminalOutputChunk(string TerminalId, string Data) : SessionUpdate;

/// <summary>A sub-agent of the session, as a session of its own.</summary>
internal sealed record SubagentUpdate(
    string SessionId, string? Title = null, WorkCapabilities? Capabilities = null, StateUpdate? State = null) : SessionUpdate;

/// <summary>What one session's assistant told another's.</summary>
internal sealed record SessionMessage(
    string MessageId, string SenderSessionId, string RecipientSessionId, IReadOnlyList<ContentBlock> Content) : SessionUpdate;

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

internal sealed record CommandsUpdate(IReadOnlyList<AvailableCommand> AvailableCommands) : SessionUpdate;

internal sealed record AvailableCommand(string Name, string Description)
{
    public string Type => "command";
}

internal sealed record ConfigUpdate(IReadOnlyList<ConfigOption> ConfigOptions) : SessionUpdate;

internal sealed record PlanUpdate(Plan Plan) : SessionUpdate;

/// <summary>The whole of a list of things to do, in place of what the client holds of it.</summary>
internal sealed record Plan(string PlanId, IReadOnlyList<PlanEntry> Entries)
{
    public string Type => "items";
}

internal sealed record PlanEntry(string Content, string Status)
{
    public string Priority => "medium";
}

/// <summary>What the assistant's own list holds, as the tool that writes it is called.</summary>
internal sealed record TodoList(IReadOnlyList<TodoEntry>? Todos);

internal sealed record TodoEntry(string? Content, string? Status);

internal static class CompactionStatus
{
    public const string InProgress = "in_progress";
    public const string Completed = "completed";
    public const string Failed = "failed";
}

internal sealed record CompactionUpdate(
    string CompactionId, string Status, IReadOnlyList<ContentBlock>? Summary = null, string? Error = null,
    [property: JsonPropertyName("_meta")] Meta? Meta = null) : SessionUpdate;

// ---- permission -------------------------------------------------------------------------------

internal sealed record PermissionParams(
    string SessionId, string Title, string? Description, ToolCallSubject Subject, IReadOnlyList<PermissionOption> Options,
    [property: JsonPropertyName("_meta")] Meta? Meta = null);

internal sealed record ToolCallSubject(SubjectCall ToolCall)
{
    public string Type => "tool_call";
}

internal sealed record SubjectCall(string ToolCallId, IReadOnlyList<ToolContent>? Content = null);

internal sealed record PermissionOption(string OptionId, string Name, string Kind);

internal sealed record PermissionResult(PermissionOutcome? Outcome, [property: JsonPropertyName("_meta")] Meta? Meta = null)
{
    /// <summary>The option the person chose; null for anything else.</summary>
    [JsonIgnore]
    public string? Chosen => Outcome is { Outcome: "selected" } ? Outcome.OptionId : null;
}

internal sealed record PermissionOutcome(string? Outcome, string? OptionId);

// ---- questions --------------------------------------------------------------------------------

/// <summary>A form for the person to fill in.</summary>
internal sealed record FormParams(string SessionId, string? ToolCallId, string Message, FormSchema RequestedSchema)
{
    public string Mode => "form";
}

internal sealed record FormSchema(IReadOnlyDictionary<string, FormField> Properties, IReadOnlyList<string>? Required)
{
    public string Type => "object";
}

/// <summary>One field: words, one of a list (<see cref="OneOf"/>) or several of it (<see cref="Items"/>).</summary>
internal sealed record FormField(
    string Type, string? Title, IReadOnlyList<FormOption>? OneOf = null, FormItems? Items = null, int? MinItems = null, int? MaxLength = null);

internal sealed record FormItems(IReadOnlyList<FormOption> AnyOf);

internal sealed record FormOption(string Const, string Title, string? Description);

internal sealed record FormResult(string? Action, IReadOnlyDictionary<string, FormValue>? Content);

/// <summary>What a field was given: words, or a list of them. Any other value is as none.</summary>
[JsonConverter(typeof(FormValueConverter))]
internal sealed record FormValue(IReadOnlyList<string> Texts);

internal sealed class FormValueConverter : JsonConverter<FormValue>
{
    public override FormValue Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var texts = new List<string>();
        if (reader.TokenType == JsonTokenType.String)
            texts.Add(reader.GetString()!);
        else if (reader.TokenType == JsonTokenType.StartArray)
        {
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                if (reader.TokenType == JsonTokenType.String)
                    texts.Add(reader.GetString()!);
                else
                    reader.Skip();
        }
        else
            reader.Skip();
        return new FormValue(texts);
    }

    public override void Write(Utf8JsonWriter writer, FormValue value, JsonSerializerOptions options) => throw new NotSupportedException();
}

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
[JsonSerializable(typeof(Incoming<TitleParams>))]
[JsonSerializable(typeof(Incoming<CancelItemParams>))]
[JsonSerializable(typeof(IncomingResult<FormResult>))]
[JsonSerializable(typeof(Outgoing<FormParams>))]
[JsonSerializable(typeof(Incoming<PromptParams>))]
[JsonSerializable(typeof(Incoming<SetConfigParams>))]
[JsonSerializable(typeof(IncomingResult<PermissionResult>))]
[JsonSerializable(typeof(TodoList))]
[JsonSerializable(typeof(FileArguments))]
[JsonSerializable(typeof(Answer<InitializeResult>))]
[JsonSerializable(typeof(Answer<NewSessionResult>))]
[JsonSerializable(typeof(Answer<ConfigResult>))]
[JsonSerializable(typeof(Answer<OptionsResult>))]
[JsonSerializable(typeof(Answer<ListResult>))]
[JsonSerializable(typeof(Answer<PromptResult>))]
[JsonSerializable(typeof(Answer<TitleResult>))]
[JsonSerializable(typeof(Answer<Empty>))]
[JsonSerializable(typeof(Outgoing<UpdateParams>))]
[JsonSerializable(typeof(Outgoing<PermissionParams>))]
[JsonSerializable(typeof(Outgoing<CancelRequestParams>))]
[JsonSerializable(typeof(Answer<PersonStanding>))]
[JsonSerializable(typeof(Outgoing<PersonHappened>))]
[JsonSerializable(typeof(Incoming<VoiceOpen>))]
[JsonSerializable(typeof(Incoming<VoiceUtterance>))]
[JsonSerializable(typeof(Incoming<AskAnswer>))]
[JsonSerializable(typeof(Incoming<ChangeDecision>))]
[JsonSerializable(typeof(Answer<ConfirmationResolution>))]
[JsonSerializable(typeof(Answer<VoiceSession>))]
[JsonSerializable(typeof(Answer<VoiceOutcome>))]
internal sealed partial class AcpJsonContext : JsonSerializerContext;
