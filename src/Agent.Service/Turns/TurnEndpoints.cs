using System.Text.Json;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace TheKrystalShip.Agent.Service.Turns;

/// <summary>The routes <see cref="TurnEndpoints.MapAssistantTurns"/> mapped, for a host to add its own metadata to.</summary>
/// <param name="Turn"><c>POST /turn</c>.</param>
/// <param name="Stop"><c>DELETE /turns/{turnId}</c>.</param>
/// <param name="Events"><c>GET /events</c>.</param>
/// <param name="Attach"><c>POST /events/attach</c>.</param>
public sealed record AssistantTurnEndpoints(
    RouteHandlerBuilder Turn,
    RouteHandlerBuilder Stop,
    RouteHandlerBuilder Events,
    RouteHandlerBuilder Attach);

/// <summary>Telling a caller's other surfaces that a conversation changed.</summary>
public static class ConversationEventsExtensions
{
    /// <summary>The origin a surface named its own event stream with, when it named one.</summary>
    public static string? OriginOf(HttpContext http) =>
        http.Request.Headers.TryGetValue(AssistantHeaders.Origin, out var named) && named.Count > 0 ? named[0] : null;

    /// <summary>
    /// The caller's other surfaces re-read <paramref name="conversation"/>: its title, place in the list and
    /// transcript just moved. A shared conversation publishes nothing — the event names a chat in the
    /// caller's own list, and a room is in nobody's.
    /// </summary>
    public static void PublishActivity(
        this IConversationEventBus bus, AssistantCaller caller, AssistantConversation conversation, string? origin)
    {
        if (conversation.Shared)
            return;

        bus.Publish(caller.OwnerKey, new ConversationEvent(
            ConversationStream.Activity, new ConversationChanged(conversation.ChatId ?? string.Empty, origin)));
    }
}

/// <summary>Turns, the stop that ends one, and the event stream every surface of a person shares.</summary>
public static class TurnEndpoints
{
    /// <summary>Maps <c>POST /turn</c>, <c>DELETE /turns/{turnId}</c>, <c>GET /events</c> and <c>POST /events/attach</c>.</summary>
    public static AssistantTurnEndpoints MapAssistantTurns(this IEndpointRouteBuilder routes)
    {
        var turn = routes.MapPost("/turn", async (
            JsonElement body,
            HttpContext http,
            IAssistantCallers callers,
            IAssistantTurnRequests requests,
            ITurnRegistry turns,
            IConversationEventBus bus,
            CancellationToken ct) =>
        {
            if (callers.Caller(http) is not { } caller)
                return Results.Unauthorized();

            var request = body.ValueKind == JsonValueKind.Object
                ? body.Deserialize<TurnRequestBody>(AssistantWire.Json)
                : null;
            if (request is null || string.IsNullOrWhiteSpace(request.Prompt))
                return Results.BadRequest(new { error = "prompt is required." });

            var prepared = await requests.PrepareAsync(http, caller, request, body, ct);
            if (prepared.Refusal is not null)
                return prepared.Refusal;

            // Frames are opted into with `Accept: text/event-stream`; everyone else gets one answer. SSE here is
            // a POST, so a browser reads it through fetch and a ReadableStream — EventSource is GET-only and
            // cannot carry the bearer.
            var wantsStream = http.Request.Headers.Accept
                .Any(v => v is not null && v.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase));
            if (!wantsStream)
                return await requests.BufferedAsync(http, caller, prepared, ct);

            var (admission, watch) = turns.AdmitWatched(caller, prepared.Conversation, prepared.Run);
            if (admission.Outcome == TurnAdmission.QueueFull)
                return QueueFull();

            // This response is the session's first consumer, attached before the turn produced anything, so
            // it misses nothing. Leaving detaches it and nothing more: the turn belongs to the session, and
            // whether it keeps running is a question about whether its person is still around, not about
            // whether this connection survived.
            await SseTurnWriter.AttachAsync(http, admission.Session!, turns, watch!);

            // Published even when the turn was cut short: one abandoned part-way may still have been
            // recorded, and saying so when nothing changed costs one re-read.
            bus.PublishActivity(caller, prepared.Conversation, ConversationEventsExtensions.OriginOf(http));
            return Results.Empty;
        });

        // A call rather than a disconnect, because a surface that is only watching holds no connection to
        // abort, and every one of the person's surfaces can see the turn. A stop ends this turn; what is
        // queued behind it proceeds.
        var stop = routes.MapDelete("/turns/{turnId}", (
            string turnId, HttpContext http, IAssistantCallers callers, ITurnRegistry turns) =>
        {
            if (callers.Caller(http) is not { } caller)
                return Results.Unauthorized();

            // A turn id belonging to another person answers exactly as an unknown one does.
            return turns.Cancel(turnId, caller.OwnerKey)
                ? Results.NoContent()
                : Results.NotFound(new { error = "There is no such turn." });
        });

        // The caller's own conversation changes, pushed as they happen. A surface that names itself with
        // X-Assistant-Origin gets its own changes back stamped with that id and skips them.
        var events = routes.MapGet("/events", async (
            HttpContext http,
            IAssistantCallers callers,
            IConversationEventBus bus,
            IAssistantStreamGuard guard,
            ITurnRegistry turns) =>
        {
            if (callers.Caller(http) is not { } caller)
                return Results.Unauthorized();

            await SseConversationWriter.WriteAsync(
                http, bus, guard, turns, caller, chat => callers.OwnChat(caller, chat).Key);
            return Results.Empty;
        });

        // Point this caller's event stream at a conversation. Turn frames go only to the streams looking at
        // the conversation they belong to; the state events keep going to every stream, because those are
        // about the chat list. What it attached to comes back on the stream rather than in this response: a
        // surface renders from frames, and answering here as well would be a second source for one state.
        var attach = routes.MapPost("/events/attach", (
            AttachRequest? request,
            HttpContext http,
            IAssistantCallers callers,
            IConversationEventBus bus,
            ITurnRegistry turns) =>
        {
            if (callers.Caller(http) is not { } caller)
                return Results.Unauthorized();

            var streamId = ConversationEventsExtensions.OriginOf(http);
            if (string.IsNullOrWhiteSpace(streamId))
                return Results.BadRequest(new { error = $"{AssistantHeaders.Origin} must name the stream to attach." });

            var own = callers.OwnChat(caller, request?.ConversationId);
            if (!bus.Attach(streamId, caller.OwnerKey, own.ChatId))
                return Results.NotFound(new { error = "There is no such stream." });

            var running = turns.Running(own.Key);
            var queued = turns.Queued(own.Key);

            // Either a turn to render, or the fact that there is none — both matter. A surface told nothing
            // cannot tell "nothing is happening" from "the frame has not arrived yet".
            bus.PublishTo(streamId, caller.OwnerKey, running is null
                ? new ConversationEvent(
                    ConversationStream.TurnQueue, new TurnQueueEvent(own.ChatId ?? string.Empty, null, queued))
                : new ConversationEvent(ConversationStream.TurnAttach, running.Snapshot(queued)));

            return Results.NoContent();
        });

        return new AssistantTurnEndpoints(turn, stop, events, attach);
    }

    /// <summary>The refusal of a turn behind too many others.</summary>
    public static IResult QueueFull() => Results.Json(
        new
        {
            error = new
            {
                code = "queue_full",
                message = "Too many turns are already waiting on this conversation. "
                        + "Wait for one to finish, or cancel one.",
            },
        },
        statusCode: StatusCodes.Status409Conflict);
}

/// <summary>
/// How a host with no reader of its own takes a turn: the conversation the body's chat id names, the body's
/// own fields, and a buffered turn run through the engine and answered whole.
/// </summary>
internal sealed class StandardTurnRequests(
    IAssistantCallers callers, ITurnRegistry turns, IConversationEventBus bus) : IAssistantTurnRequests
{
    public ValueTask<TurnPreparation> PrepareAsync(
        HttpContext http, AssistantCaller caller, TurnRequestBody request, JsonElement body, CancellationToken ct) =>
        ValueTask.FromResult(new TurnPreparation(
            callers.Conversation(http, caller, request.ConversationId),
            new TurnRun(request.Prompt!, request.Style, request.Speak ?? false)));

    public async Task<IResult> BufferedAsync(
        HttpContext http, AssistantCaller caller, TurnPreparation turn, CancellationToken ct)
    {
        var admission = turns.Admit(caller, turn.Conversation, turn.Run);
        if (admission.Outcome == TurnAdmission.QueueFull)
            return TurnEndpoints.QueueFull();

        var session = admission.Session!;
        await session.Finished.WaitAsync(ct);
        bus.PublishActivity(caller, turn.Conversation, ConversationEventsExtensions.OriginOf(http));

        var done = session.Done;
        return Results.Ok(new TurnAnswer(
            done?.Text ?? session.TextSoFar, session.Proposals, done?.Usage, done?.TurnId ?? 0, session.Error is not null));
    }
}
