using System.Text.Json;
using System.Text.Json.Serialization;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Plugin;

// The frames and bodies of the browser-facing contract (docs/wire-contract.md). Every frame carries its
// name twice, as the SSE event: line and as the in-band type, and its seq when it came from the
// harness's log, so a client that reattaches asks for the frames after the last seq it saw.

/// <summary>One frame a plugin relays to a person.</summary>
internal abstract record BrowserFrame
{
    /// <summary>The frame's name: the SSE <c>event:</c> and the in-band <c>type</c>.</summary>
    public abstract string Type { get; }

    /// <summary>The harness's position for the frame in its turn; reattach asks for the frames after it.</summary>
    public long? Seq { get; set; }
}

internal sealed record TurnStartedWire : BrowserFrame
{
    public override string Type => "turn.started";
    public string TurnId { get; set; } = "";
    public string ConversationId { get; set; } = "";

    /// <summary>The turn ahead of this one in the conversation, when it waits behind one; the stream shows nothing more until that turn ends.</summary>
    public string? QueuedBehind { get; set; }

    /// <summary>How many turns of the conversation are ahead of this one; absent when it runs at once.</summary>
    public int? Ahead { get; set; }
}

/// <summary>
/// <c>turn.started</c> on the person's event stream (<c>GET /events</c>): one of their turns was opened,
/// possibly from another surface. The turn's own stream is <c>GET /turns/{turnId}/events</c>.
/// </summary>
internal sealed record PersonTurnStartedWire : BrowserFrame
{
    public override string Type => "turn.started";
    public string ConversationId { get; set; } = "";
    public string TurnId { get; set; } = "";
    public string Prompt { get; set; } = "";
    public string StartedBy { get; set; } = "";
    public DateTimeOffset StartedAt { get; set; }
    public string? QueuedBehind { get; set; }
}

/// <summary><c>turn.ended</c> on the person's event stream: <c>outcome</c> is <c>ok</c>, <c>error</c> or <c>cancelled</c>.</summary>
internal sealed record PersonTurnEndedWire : BrowserFrame
{
    public override string Type => "turn.ended";
    public string ConversationId { get; set; } = "";
    public string TurnId { get; set; } = "";
    public string Outcome { get; set; } = "";
}

internal sealed record TextDeltaWire : BrowserFrame
{
    public override string Type => "text.delta";
    public string Text { get; set; } = "";
}

/// <summary>The reply text sent so far is taken back; the <c>text.delta</c> frames that follow are the reply.</summary>
internal sealed record TextResetWire : BrowserFrame
{
    public override string Type => "text.reset";
}

/// <summary>One spoken sentence of a turn that asked to be read aloud; <see cref="Data"/> is base64 audio of <see cref="Mime"/>.</summary>
internal sealed record AudioDeltaWire : BrowserFrame
{
    public override string Type => "audio.delta";
    public string Mime { get; set; } = "";
    public string Data { get; set; } = "";
}

internal sealed record ThinkingDeltaWire : BrowserFrame
{
    public override string Type => "thinking.delta";
    public string Text { get; set; } = "";
}

internal sealed record CompactingWire : BrowserFrame
{
    public override string Type => "context.compacting";
    public string Stage { get; set; } = "";
}

internal sealed record ToolStartWire : BrowserFrame
{
    public override string Type => "tool.start";
    public string Id { get; set; } = "";
    public string Tool { get; set; } = "";
    public JsonElement? Arguments { get; set; }
    public string? Title { get; set; }
    public string? Class { get; set; }
}

internal sealed record ProgressWire : BrowserFrame
{
    public override string Type => "progress";
    public string Id { get; set; } = "";
    public string Tool { get; set; } = "";
    public string Label { get; set; } = "";
    public string Status { get; set; } = "active";
}

internal sealed record ToolResultWire : BrowserFrame
{
    public override string Type => "tool.result";
    public string Id { get; set; } = "";
    public string Tool { get; set; } = "";
    public string Summary { get; set; } = "";
    public string? Outcome { get; set; }
    public JsonElement? Result { get; set; }
    public long DurationMs { get; set; }
    public bool IsError { get; set; }
    public bool? Refused { get; set; }
}

internal sealed record DoneWire : BrowserFrame
{
    public override string Type => "done";
    public string Text { get; set; } = "";
    public DateTimeOffset CompletedAt { get; set; }
    public TurnUsage? Usage { get; set; }
    public long TurnId { get; set; }
}

internal sealed record ErrorWire : BrowserFrame
{
    public override string Type => "error";
    public string Code { get; set; } = "";
    public string Message { get; set; } = "";
}

internal sealed record LogGapWire : BrowserFrame
{
    public override string Type => "log.gap";
    public long FirstSeq { get; set; }
}

/// <summary>A change a tool made on a turn, which the person may undo.</summary>
internal sealed record ProposalWire : BrowserFrame
{
    public override string Type => "proposal";
    public string Id { get; set; } = "";
    public string Tool { get; set; } = "";
    public string Handle { get; set; } = "";

    /// <summary><c>change</c>: already made, and offered to keep or undo.</summary>
    public string Kind { get; set; } = ConfirmationKinds.Change;

    /// <summary>What a change edited, for the diff; absent otherwise.</summary>
    public IReadOnlyList<ChangeEdit>? Edits { get; set; }
    public string Verb { get; set; } = "";
    public string Subject { get; set; } = "";
    public string Target { get; set; } = "";
    public string Summary { get; set; } = "";
    public DateTimeOffset ExpiresAt { get; set; }
}

/// <summary>
/// Questions the assistant put to the person. The turn ends after this frame; the answer is the
/// person's next message (<see cref="TurnBody.Answers"/>).
/// </summary>
internal sealed record QuestionWire : BrowserFrame
{
    public override string Type => "question";

    /// <summary>The assistant's <c>ask_question</c> call, which also appears as a <c>tool.result</c>.</summary>
    public string Id { get; set; } = "";

    public IReadOnlyList<AskedQuestion> Questions { get; set; } = [];
}

internal sealed record ConversationStartedWire : BrowserFrame
{
    public override string Type => "conversation.started";
    public string ConversationId { get; set; } = "";
    public BranchOrigin? BranchedFrom { get; set; }
}

internal sealed record ConversationUpdatedWire : BrowserFrame
{
    public override string Type => "conversation.updated";
    public string ConversationId { get; set; } = "";
    public string Change { get; set; } = "";
}

internal sealed record ConversationDeletedWire : BrowserFrame
{
    public override string Type => "conversation.deleted";
    public string ConversationId { get; set; } = "";
}

internal sealed record ConversationSwitchesWire : BrowserFrame
{
    public override string Type => "conversation.switches";
    public string ConversationId { get; set; } = "";
    public bool Think { get; set; }
}

/// <summary>
/// <c>permission.asked</c>: a call waits on the person's answer. On a turn's stream <see cref="Id"/> is the call;
/// on the person's event stream <see cref="ConversationId"/> and <see cref="TurnId"/> say where it waits.
/// </summary>
internal sealed record PermissionAskedWire : BrowserFrame
{
    public override string Type => "permission.asked";
    public string Id { get; set; } = "";
    public string RequestId { get; set; } = "";
    public string Tool { get; set; } = "";
    public string Permission { get; set; } = "";
    public IReadOnlyList<string> Patterns { get; set; } = [];
    public IReadOnlyList<string> Always { get; set; } = [];
    public string Title { get; set; } = "";
    public string? Summary { get; set; }
    public IReadOnlyList<ChangeEdit>? Edits { get; set; }
    public string? ConversationId { get; set; }
    public string? TurnId { get; set; }

    public static PermissionAskedWire Of(PermissionRequest request, string? conversationId = null, string? turnId = null) => new()
    {
        Id = request.CallId,
        RequestId = request.RequestId,
        Tool = request.Tool,
        Permission = request.Permission,
        Patterns = request.Patterns,
        Always = request.Always,
        Title = request.Title,
        Summary = request.Summary,
        Edits = request.Edits,
        ConversationId = conversationId,
        TurnId = turnId,
    };
}

/// <summary><c>permission.replied</c>: an ask was answered (<c>once</c>, <c>always</c> or <c>reject</c>), or ended with its turn.</summary>
internal sealed record PermissionRepliedWire : BrowserFrame
{
    public override string Type => "permission.replied";
    public string? Id { get; set; }
    public string RequestId { get; set; } = "";
    public string Reply { get; set; } = "";
    public string? Message { get; set; }
    public string? ConversationId { get; set; }
    public string? TurnId { get; set; }
}

/// <summary>The body of <c>POST /turns/{turnId}/permissions/{requestId}</c>.</summary>
internal sealed record PermissionReplyBody
{
    public string? Reply { get; set; }
    public string? Message { get; set; }
}

internal sealed record ProposalStagedWire : BrowserFrame
{
    public override string Type => "proposal.staged";
    public string ConversationId { get; set; } = "";
    public string Handle { get; set; } = "";
    public string Kind { get; set; } = ConfirmationKinds.Change;
    public IReadOnlyList<ChangeEdit>? Edits { get; set; }
    public string Verb { get; set; } = "";
    public string Subject { get; set; } = "";
    public string Target { get; set; } = "";
    public string Summary { get; set; } = "";
    public DateTimeOffset ExpiresAt { get; set; }
}

/// <summary><c>image.queued</c>: a picture job waits; <see cref="Place"/> 1 is the next to run.</summary>
internal sealed record ImageQueuedWire : BrowserFrame
{
    public override string Type => FrameTypes.ImageQueued;
    public string ImageId { get; set; } = "";
    public string ConversationId { get; set; } = "";
    public int Place { get; set; }
}

/// <summary><c>image.progress</c>: a picture job has the card; step 0 is the models loading.</summary>
internal sealed record ImageProgressWire : BrowserFrame
{
    public override string Type => FrameTypes.ImageProgress;
    public string ImageId { get; set; } = "";
    public string ConversationId { get; set; } = "";
    public int Step { get; set; }
    public int Of { get; set; }
}

/// <summary><c>image.ready</c>: the picture is drawn; its bytes are at the conversation's image route.</summary>
internal sealed record ImageReadyWire : BrowserFrame
{
    public override string Type => FrameTypes.ImageReady;
    public string ImageId { get; set; } = "";
    public string ConversationId { get; set; } = "";
    public ConversationImage Image { get; set; } = new();
}

/// <summary><c>image.failed</c>: a picture job produced no picture.</summary>
internal sealed record ImageFailedWire : BrowserFrame
{
    public override string Type => FrameTypes.ImageFailed;
    public string ImageId { get; set; } = "";
    public string ConversationId { get; set; } = "";
    public string Reason { get; set; } = "";
    public string Message { get; set; } = "";
}

/// <summary><c>image.kept</c>: a picture was kept, on this surface or another.</summary>
internal sealed record ImageKeptWire : BrowserFrame
{
    public override string Type => FrameTypes.ImageKept;
    public string ImageId { get; set; } = "";
    public string ConversationId { get; set; } = "";
}

/// <summary><c>image.discarded</c>: a picture was deleted, by the person or when its time ran out.</summary>
internal sealed record ImageDiscardedWire : BrowserFrame
{
    public override string Type => FrameTypes.ImageDiscarded;
    public string ImageId { get; set; } = "";
    public string ConversationId { get; set; } = "";
}

internal sealed record ProposalRunningWire : BrowserFrame
{
    public override string Type => "proposal.running";
    public string ConversationId { get; set; } = "";
    public string Handle { get; set; } = "";
}

internal sealed record ProposalResolvedWire : BrowserFrame
{
    public override string Type => "proposal.resolved";
    public string ConversationId { get; set; } = "";
    public string Handle { get; set; } = "";
    public string Status { get; set; } = "";
    public string? Result { get; set; }
    public DateTimeOffset At { get; set; }
}

/// <summary>A step of a confirmed action that is running.</summary>
internal sealed record ConfirmProgressWire : BrowserFrame
{
    public override string Type => "progress";
    public string Label { get; set; } = "";
    public string Status { get; set; } = "active";
}

/// <summary>What a confirmation came to: the buffered answer, and the terminal <c>result</c> frame of the streamed one.</summary>
internal sealed record ConfirmResultWire : BrowserFrame
{
    public override string Type => "result";
    public string Handle { get; set; } = "";
    public string Decision { get; set; } = "";
    public string Status { get; set; } = "";
    public bool Success { get; set; }
    public string Text { get; set; } = "";
    public JsonElement? Card { get; set; }
}

/// <summary>The body of <c>POST /confirm</c>.</summary>
internal sealed record ConfirmBody
{
    public string? Handle { get; set; }
    public string? Decision { get; set; }

    /// <summary>The conversation a change or edit belongs to, so one the plugin no longer holds is found again.</summary>
    public string? ConversationId { get; set; }
}

/// <summary>The answer of a turn asked for without <c>Accept: text/event-stream</c>.</summary>
internal sealed record TurnAnswerWire
{
    public string Text { get; set; } = "";
    public DateTimeOffset CompletedAt { get; set; }
    public TurnUsage? Usage { get; set; }
    public long TurnId { get; set; }
}

/// <summary>The body of a refusal: a sentence a person can read, and the code a client acts on.</summary>
internal sealed record RefusalWire(string Error, string Code);

/// <summary>The body of <c>POST /turn</c>.</summary>
internal sealed record TurnBody
{
    /// <summary>The message. Optional when <see cref="Answers"/> or <see cref="Attachments"/> is given.</summary>
    public string? Prompt { get; set; }

    /// <summary>The person's answers to the questions the previous turn asked, in the shape of <see cref="QuestionAnswer"/>.</summary>
    public IReadOnlyList<QuestionAnswer>? Answers { get; set; }

    /// <summary>The ids of the person's uploads the message carries (<c>POST /attachments</c>), in order.</summary>
    public IReadOnlyList<string>? Attachments { get; set; }
    public string? ConversationId { get; set; }
    public string? MessageId { get; set; }
    public string? Style { get; set; }

    /// <summary>Whether the reply is read aloud as it is written, as <c>audio.delta</c> frames.</summary>
    public bool? Speak { get; set; }

    /// <summary><c>wav</c> (the default) or <c>pcm</c> (24 kHz mono 16-bit, for a voice channel).</summary>
    public string? SpeechFormat { get; set; }
}

/// <summary>The body of <c>POST /commands/{name}</c>.</summary>
internal sealed record CommandBody
{
    public string? ConversationId { get; set; }
    public string? Argument { get; set; }
}

/// <summary>A parameter of a tool, as <c>GET /tools</c> lists it.</summary>
internal sealed record ToolParameterView
{
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public bool Required { get; set; }
    public string Type { get; set; } = "string";
    public IReadOnlyList<string>? AllowedValues { get; set; }
}

/// <summary>A tool of the plugin's catalog, as <c>GET /tools</c> lists it.</summary>
internal sealed record ToolView
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string Class { get; set; } = "";
    public bool? Deferred { get; set; }
    public IReadOnlyList<ToolParameterView> Parameters { get; set; } = [];
}

/// <summary>The answer to <c>GET /tools</c>.</summary>
internal sealed record ToolList
{
    public IReadOnlyList<ToolView> Tools { get; set; } = [];
}

/// <summary>A skill of the plugin's profile, as <c>GET /skills</c> lists it: what it is called and what it does.</summary>
internal sealed record SkillView
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
}

/// <summary>The answer to <c>GET /skills</c>.</summary>
internal sealed record SkillList
{
    public IReadOnlyList<SkillView> Skills { get; set; } = [];
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(TurnStartedWire))]
[JsonSerializable(typeof(TextDeltaWire))]
[JsonSerializable(typeof(TextResetWire))]
[JsonSerializable(typeof(AudioDeltaWire))]
[JsonSerializable(typeof(ThinkingDeltaWire))]
[JsonSerializable(typeof(CompactingWire))]
[JsonSerializable(typeof(ToolStartWire))]
[JsonSerializable(typeof(ProgressWire))]
[JsonSerializable(typeof(ToolResultWire))]
[JsonSerializable(typeof(DoneWire))]
[JsonSerializable(typeof(ErrorWire))]
[JsonSerializable(typeof(LogGapWire))]
[JsonSerializable(typeof(ProposalWire))]
[JsonSerializable(typeof(QuestionWire))]
[JsonSerializable(typeof(PersonTurnStartedWire))]
[JsonSerializable(typeof(PersonTurnEndedWire))]
[JsonSerializable(typeof(ConversationStartedWire))]
[JsonSerializable(typeof(ConversationUpdatedWire))]
[JsonSerializable(typeof(ConversationDeletedWire))]
[JsonSerializable(typeof(ConversationSwitchesWire))]
[JsonSerializable(typeof(ImageQueuedWire))]
[JsonSerializable(typeof(ImageProgressWire))]
[JsonSerializable(typeof(ImageReadyWire))]
[JsonSerializable(typeof(ImageFailedWire))]
[JsonSerializable(typeof(ImageKeptWire))]
[JsonSerializable(typeof(ImageDiscardedWire))]
[JsonSerializable(typeof(ProposalStagedWire))]
[JsonSerializable(typeof(PermissionAskedWire))]
[JsonSerializable(typeof(PermissionRepliedWire))]
[JsonSerializable(typeof(PermissionReplyBody))]
[JsonSerializable(typeof(ProposalRunningWire))]
[JsonSerializable(typeof(ProposalResolvedWire))]
[JsonSerializable(typeof(ConfirmProgressWire))]
[JsonSerializable(typeof(ConfirmResultWire))]
[JsonSerializable(typeof(ConfirmBody))]
[JsonSerializable(typeof(TurnAnswerWire))]
[JsonSerializable(typeof(RefusalWire))]
[JsonSerializable(typeof(TurnBody))]
[JsonSerializable(typeof(CommandBody))]
[JsonSerializable(typeof(ToolList))]
[JsonSerializable(typeof(SkillList))]
internal sealed partial class BrowserWireJsonContext : JsonSerializerContext;
