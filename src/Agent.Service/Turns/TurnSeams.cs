using System.Text.Json;

using Microsoft.AspNetCore.Http;

namespace TheKrystalShip.Agent.Service.Turns;

/// <summary>A turn as its host's runner receives it.</summary>
/// <param name="TurnId">The id every frame of this turn is named by.</param>
/// <param name="Caller">Who asked.</param>
/// <param name="Conversation">The conversation it runs against.</param>
/// <param name="Run">What was asked, and what the host read from the request for itself.</param>
/// <param name="Session">The session running it, for the reply as it stands.</param>
public sealed record AssistantTurnContext(
    string TurnId,
    AssistantCaller Caller,
    AssistantConversation Conversation,
    TurnRun Run,
    TurnSession Session);

/// <summary>
/// What a turn produces, as frames: the host's own assistant, answering.
/// </summary>
/// <remarks>
/// <para>
/// <b>The frames are produced once, here.</b> The engine hands every one to each surface watching the
/// turn, so two surfaces cannot be shown different renderings of it. A runner yields the standard frames
/// (<see cref="TurnStream"/>) and any of its product's own; the engine reads the standard ones into the
/// snapshot a late watcher is given and passes the rest through.
/// </para>
/// <para>
/// <b>What the caller may do is evaluated here, when the turn runs</b> — not when it was queued — so a
/// grant removed while it waited is gone from it.
/// </para>
/// <para>
/// A runner ends a turn with <c>done</c> or <c>error</c>. When the turn is stopped the runner's
/// enumeration is cancelled and the engine writes the <c>done</c> that says so.
/// </para>
/// </remarks>
public interface IAssistantTurnRunner
{
    IAsyncEnumerable<TurnFrame> RunAsync(AssistantTurnContext turn, CancellationToken ct);
}

/// <summary>The body of <c>POST /turn</c>, as every assistant reads it.</summary>
/// <param name="Prompt">What was asked. Required.</param>
/// <param name="ConversationId">The per-chat id the client named; null for its bare conversation.</param>
/// <param name="Style">The shape the reply is needed in: <c>voice</c>, or absent for the written answer.</param>
/// <param name="Speak">Whether the reply is read aloud as it is written. Ignored by a host that cannot speak.</param>
public sealed record TurnRequestBody(
    string? Prompt, string? ConversationId = null, string? Style = null, bool? Speak = null);

/// <summary>A turn request, read: the conversation it addresses and what to run, or why it is refused.</summary>
public sealed record TurnPreparation(AssistantConversation Conversation, TurnRun Run, IResult? Refusal = null)
{
    public static TurnPreparation Refused(IResult refusal) =>
        new(new AssistantConversation(string.Empty, string.Empty, null, false), new TurnRun(string.Empty), refusal);
}

/// <summary>
/// How a host reads <c>POST /turn</c>, and what it answers a caller that asked for no stream.
/// </summary>
/// <remarks>
/// Optional: without one, the conversation is <see cref="IAssistantCallers.Conversation"/> for the body's
/// chat id, the run is the body's own fields, and a buffered turn runs through the engine and answers with
/// <see cref="TurnAnswer"/>.
/// </remarks>
public interface IAssistantTurnRequests
{
    /// <summary>
    /// The conversation and the run for this request. <paramref name="body"/> is the whole request body,
    /// for what the host reads beyond <paramref name="request"/>.
    /// </summary>
    ValueTask<TurnPreparation> PrepareAsync(
        HttpContext http, AssistantCaller caller, TurnRequestBody request, JsonElement body, CancellationToken ct);

    /// <summary>The answer to a turn asked for without <c>Accept: text/event-stream</c>.</summary>
    Task<IResult> BufferedAsync(
        HttpContext http, AssistantCaller caller, TurnPreparation turn, CancellationToken ct);
}

/// <summary>A buffered turn's answer when the host keeps none of its own.</summary>
/// <param name="Text">The reply.</param>
/// <param name="Proposals">What it proposed, as the host's <c>command.proposed</c> payloads.</param>
/// <param name="Usage">The turn's token accounting.</param>
/// <param name="TurnId">The recorded turn, or <c>0</c>.</param>
/// <param name="Failed">Whether the turn ended in an error.</param>
public sealed record TurnAnswer(
    string Text, IReadOnlyList<object> Proposals, UsageDto? Usage, long TurnId, bool Failed);

/// <summary>
/// The proposals still waiting on a caller in one of their conversations, restated when the conversation
/// is loaded.
/// </summary>
/// <remarks>
/// Load-bearing, not a convenience: a proposal is otherwise only a <c>command.proposed</c> frame, which
/// reaches the surfaces attached when it was made — so a reload, a second device or a notification's
/// tap-through would land on a reply saying it proposed something with nothing to agree to. Restated as
/// the same payload the live frame carries, so a client renders both through one path. Optional; a host
/// without one restates nothing.
/// </remarks>
public interface IAssistantPendingProposals
{
    IReadOnlyList<object> PendingIn(AssistantCaller caller, AssistantConversation conversation);
}

internal sealed class NoPendingProposals : IAssistantPendingProposals
{
    public IReadOnlyList<object> PendingIn(AssistantCaller caller, AssistantConversation conversation) => [];
}

/// <summary>
/// Whether an open event stream's caller may still hold it — checked on every heartbeat, so a stream held
/// for an hour does not outlive the sign-out meant to end it. Optional; without one a stream lasts as long
/// as its connection.
/// </summary>
public interface IAssistantStreamGuard
{
    ValueTask<bool> EndedAsync(AssistantCaller caller, CancellationToken ct);
}

internal sealed class OpenStreams : IAssistantStreamGuard
{
    public ValueTask<bool> EndedAsync(AssistantCaller caller, CancellationToken ct) => ValueTask.FromResult(false);
}
