using System.Text.Json;
using System.Text.Json.Serialization;

using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Agent.Service.Turns;

// The frames of the assistant wire contract (docs/wire-contract.md) as every assistant built on this
// package writes them. These shapes are the public compatibility boundary: several sites consume them on
// independent deploy cadences, so a field is added, never renamed, and a client ignores what it does not
// know. A frame is a name and a payload; the payloads a host owns — a proposal, a tool's card, a frame of
// the product's own — travel as whatever the host hands over.

/// <summary>How every frame and body in this package is written.</summary>
public static class AssistantWire
{
    /// <summary>
    /// Web defaults (camelCase, case-insensitive) with enums as camelCase strings, so a card's enums read
    /// <c>"warn"</c> or <c>"pass"</c> rather than opaque integers. Nulls are written: an absent optional
    /// field is one a record marks to be skipped, never one the writer drops on its own.
    /// </summary>
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };
}

/// <summary>The turn-stream event names — the SSE <c>event:</c> line and the in-band <c>type</c>.</summary>
public static class TurnStream
{
    public const string TextDelta = "text.delta";
    public const string ThinkingDelta = "thinking.delta";

    /// <summary>
    /// <c>context.compacting</c> — the context is being reduced to fit the model's window, so a surface
    /// can show a wait that would otherwise look like a stall.
    /// </summary>
    public const string Compacting = "context.compacting";
    public const string ToolStart = "tool.start";
    public const string ToolResult = "tool.result";
    public const string Progress = "progress";
    public const string CommandProposed = "command.proposed";
    public const string Done = "done";
    public const string Error = "error";

    /// <summary>
    /// <c>result</c> — the terminal frame of a streamed <c>/confirm</c>, carrying the whole answer a
    /// buffered caller gets. Preceded by <see cref="Progress"/> steps and heartbeat comments that keep a
    /// long confirmation's socket alive.
    /// </summary>
    public const string Result = "result";

    /// <summary>
    /// <c>audio.delta</c> — one sentence of the reply, spoken, as a self-contained audio file. Emitted only
    /// when the turn asked to be spoken and the host has a speech engine, interleaved with
    /// <see cref="TextDelta"/> rather than following it: the first sentence is synthesised while the model
    /// is still writing the third.
    /// </summary>
    public const string AudioDelta = "audio.delta";
}

/// <summary>The event names <c>GET /events</c> frames, in the SSE <c>event:</c> line and the in-band <c>type</c>.</summary>
public static class ConversationStream
{
    /// <summary>The opening frame, naming this stream so a client can recognise its own echoes.</summary>
    public const string Hello = "hello";

    /// <summary>A conversation's switches now stand somewhere; the payload says where.</summary>
    public const string Switches = "conversation.switches";

    /// <summary>A conversation was started and is now listable.</summary>
    public const string Started = "conversation.started";

    /// <summary>A conversation was hidden and should leave the list.</summary>
    public const string Deleted = "conversation.deleted";

    /// <summary>The verdict standing on one turn; the payload names the turn and what it now says.</summary>
    public const string Feedback = "conversation.feedback";

    /// <summary>
    /// A conversation's log grew — a turn, or a compaction checkpoint. The payload names the conversation
    /// and nothing more: what changed is the transcript, which a client re-reads rather than has mirrored
    /// to it frame by frame.
    /// </summary>
    public const string Activity = "conversation.activity";

    /// <summary>
    /// The whole state of a turn in progress: what a surface must render before the live frames make
    /// sense. Sent when a surface attaches to a conversation, and again as a redraw when one falls too far
    /// behind to be given deltas.
    /// </summary>
    public const string TurnAttach = "turn.attach";

    /// <summary>What is running on a conversation and what is waiting behind it, restated whole.</summary>
    public const string TurnQueue = "turn.queue";
}

/// <summary>One frame to write: the SSE event name, and the payload that goes in its <c>data</c>.</summary>
public sealed record TurnFrame(string Name, object Payload);

/// <summary>
/// Token accounting for a turn, in tokens (never a percentage): the prompt the model evaluated, what it
/// generated, the sum, the context window, and what is left. Null when the backend reported no counts.
/// </summary>
public sealed record UsageDto(
    int PromptTokens, int ResponseTokens, int UsedTokens, int ContextWindow, int RemainingTokens)
{
    public static UsageDto? From(LlmUsage? usage) => usage is null
        ? null
        : new UsageDto(
            usage.PromptTokens, usage.ResponseTokens, usage.UsedTokens,
            usage.ContextWindow, usage.RemainingTokens);
}

/// <summary>
/// <c>audio.delta</c> — one sentence of the reply as playable audio.
/// </summary>
/// <param name="Seq">
/// Its position in the spoken answer, from zero. Sentences are emitted in order, so this is a consistency
/// check rather than a sort key: a client that sees a gap has dropped one.
/// </param>
/// <param name="Mime">What <paramref name="Data"/> is.</param>
/// <param name="Data">
/// The audio, base64. It rides the frame rather than a URL: the stream is already authenticated and
/// already ordered against the text it belongs to, where a URL would need its own auth, its own lifetime
/// and a second round trip per sentence.
/// </param>
public sealed record AudioEvent(int Seq, string Mime, string Data);

/// <summary><c>text.delta</c> — one incremental slice of the reply.</summary>
public sealed record TokenEvent(string Text);

/// <summary><c>thinking.delta</c> — one incremental slice of the model's reasoning.</summary>
public sealed record ThinkingEvent(string Text);

/// <summary>
/// <c>context.compacting</c> — a stage of fitting the context to the window: <c>clearing</c> (old tool
/// outputs replaced with a placeholder) or <c>summarizing</c> (the history folded into a checkpoint by a
/// model call, announced before it runs).
/// </summary>
public sealed record CompactingEvent(string Stage);

/// <summary>
/// <c>tool.start</c> — a tool is about to run. <see cref="Id"/> pairs it with its
/// <see cref="ToolResultEvent"/>. <see cref="Label"/> is the short phrase to show while it runs, read from
/// the tool's catalog entry, so no surface keeps a name-to-label map of its own; a surface given none
/// prettifies <see cref="Tool"/>.
/// </summary>
public sealed record ToolStartEvent(
    string Id,
    string Tool,
    JsonElement Arguments,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Label = null);

/// <summary>
/// <c>tool.result</c> — a tool finished. <see cref="Summary"/> is the text the model was given, always
/// present. <see cref="Result"/> is the structured card a client draws, present only for a tool that
/// produces one and omitted from the frame otherwise.
/// </summary>
public sealed record ToolResultEvent(
    string Id,
    string Tool,
    string Summary,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? Result = null);

/// <summary>
/// <c>progress</c> — one step of a long-running tool's own progress, reported while it runs, so a client
/// can show a stepper instead of waiting silently for its single <c>tool.result</c>. Never terminal on
/// its own. <see cref="Status"/> is <c>"active"</c>: a step is reported when it begins.
/// </summary>
public sealed record ProgressEvent(
    string Tool,
    string Key,
    string Label,
    string Status,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Id = null);

/// <summary>What a proposal is about: <c>command.proposed.subject</c>.</summary>
public sealed record CommandSubject(string Resource, string Id);

/// <summary>
/// <c>done</c> — terminal success: the whole reply and the turn's token <see cref="Usage"/>.
/// <see cref="TurnId"/> names the turn just recorded, so a client can rate the answer it received; it is
/// <c>0</c> when the turn could not be recorded, which a client reads as nothing to act on.
/// </summary>
public sealed record DoneEvent(
    string Text, DateTimeOffset CompletedAt, UsageDto? Usage = null, long TurnId = 0);

/// <summary>
/// <c>error</c> — terminal failure, in band, because the stream is already a 200. <see cref="Code"/> is a
/// coarse closed bucket (<c>assistant_failed</c>); <see cref="Message"/> carries the detail.
/// </summary>
public sealed record StreamErrorEvent(string Code, string Message);

/// <summary>
/// One tool call as the attach snapshot states it, mirroring the pair of live frames so a surface that
/// attached late renders the call through the same component as one it watched happen.
/// </summary>
public sealed record TurnToolState(
    string Id,
    string Name,
    JsonElement Arguments,
    string State,
    string? Summary,
    JsonElement? Card);

/// <summary>A queued turn as a snapshot names it: enough to show it and to cancel it.</summary>
public sealed record QueuedTurn(string TurnId, string Prompt);

/// <summary>
/// <c>turn.attach</c> — everything a consumer needs to render a turn it did not watch from the start. It is
/// both the greeting a late attach gets and the redraw a consumer that fell behind gets, so there is one
/// way to arrive at a correct view. <see cref="Proposals"/> are the host's <c>command.proposed</c>
/// payloads, as they were sent.
/// </summary>
public sealed record TurnAttachEvent(
    string TurnId,
    string ConversationId,
    string Prompt,
    string State,
    string Text,
    string? Thinking,
    IReadOnlyList<TurnToolState> Tools,
    IReadOnlyList<object> Proposals,
    IReadOnlyList<QueuedTurn> Queued,
    DoneEvent? Done,
    StreamErrorEvent? Error);

/// <summary><c>turn.queue</c> — what is running on a conversation and what is waiting behind it.</summary>
public sealed record TurnQueueEvent(
    string ConversationId, string? RunningTurnId, IReadOnlyList<QueuedTurn> Queued);

/// <summary>The opening frame of an event stream: the id this connection answers to.</summary>
public sealed record StreamHello(string StreamId);

/// <summary>
/// Something happened to a conversation. <paramref name="Origin"/> is the stream id of the connection
/// whose caller caused it, when one named itself — a surface skips its own, having already applied the
/// change it asked for. Null when nothing named itself, which every stream then applies.
/// </summary>
public sealed record ConversationChanged(string ConversationId, string? Origin);

/// <summary>
/// Where a conversation's switches now stand, effective — resolved against the host's configured default
/// exactly as the listing resolves them, so a surface applying this frame lands on the value it would read
/// back.
/// </summary>
public sealed record SwitchesChanged(string ConversationId, string? Origin, bool Think, bool Autorun);

/// <summary>
/// The verdict that now stands on one turn. <paramref name="Rating"/> is null when a verdict was
/// withdrawn — the shape the transcript reads back, so applying this frame and re-reading the history
/// land on the same bubble.
/// </summary>
public sealed record FeedbackChanged(
    string ConversationId, string? Origin, long TurnId, string? Rating, string? Note);

/// <summary>One frame to fan out on the event stream: the event name and its payload.</summary>
public sealed record ConversationEvent(string Name, object Payload);

/// <summary>
/// The body of <c>POST /events/attach</c>: which conversation this caller's event stream is looking at.
/// Null or blank detaches it, the honest state for a surface showing no conversation.
/// </summary>
public sealed record AttachRequest(string? ConversationId = null);
