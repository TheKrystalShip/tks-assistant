using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Service.Turns;
using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Agent.Service.Conversations;

/// <summary>The routes <see cref="ConversationEndpoints.MapAssistantConversations"/> mapped, for a host to add its own metadata to.</summary>
public sealed record AssistantConversationEndpoints(
    RouteHandlerBuilder List,
    RouteHandlerBuilder Read,
    RouteHandlerBuilder Delete,
    RouteHandlerBuilder Feedback,
    RouteHandlerBuilder Compact);

/// <summary>A caller's own conversations: listing, reading, hiding, rating a turn, and compacting.</summary>
/// <remarks>
/// Every route addresses the caller's own chats through <see cref="IAssistantCallers.OwnChat"/>, so an id in
/// a path can only ever reach the caller's own conversation; an unknown id is an empty transcript, never
/// somebody else's.
/// </remarks>
public static class ConversationEndpoints
{
    public static AssistantConversationEndpoints MapAssistantConversations(this IEndpointRouteBuilder routes)
    {
        // Each row carries the switches standing on that conversation, so this one call re-states what
        // every chat is set to.
        var list = routes.MapGet("/conversations", async (
            HttpContext http, IAssistantCallers callers, IConversationStore store, IOptions<LlmBackendOptions> llm,
            IOptions<AssistantConsumerOptions> consumer, CancellationToken ct) =>
        {
            if (callers.Caller(http) is not { } caller)
                return Results.Unauthorized();

            var chats = callers.ChatsOf(caller);
            return Results.Ok((await store.ListConversationsAsync(consumer.Value.Consumer, chats, cancellationToken: ct))
                .Select(s => ConversationHistory.Summary(s, chats, llm.Value.Think))
                .ToArray());
        });

        // One chat's whole transcript, oldest first, with the switches resolved as the next turn will
        // resolve them and what still waits on the caller in it.
        var read = routes.MapGet("/conversations/{id}", async (
            string id,
            HttpContext http,
            IAssistantCallers callers,
            IConversationStore store,
            IAssistantPendingProposals pending,
            IOptions<LlmBackendOptions> llm,
            IOptions<AssistantConsumerOptions> consumer,
            CancellationToken ct) =>
        {
            if (callers.Caller(http) is not { } caller)
                return Results.Unauthorized();

            var own = callers.OwnChat(caller, id);
            var entries = (await store.GetHistoryAsync(consumer.Value.Consumer, own.Key, ct))
                .Select(ConversationHistory.Entry).ToArray();
            var preferences = await store.GetPreferencesAsync(consumer.Value.Consumer, own.Key, ct);

            return Results.Ok(new ConversationHistoryDto(
                own.ChatId ?? string.Empty,
                entries,
                preferences.Think ?? llm.Value.Think,
                preferences.Autorun ?? false,
                pending.PendingIn(caller, own)));
        });

        // Hides one of the caller's chats from their list and keeps the whole transcript in the append-only
        // history. Idempotent; a later turn on the same id brings it back.
        var delete = routes.MapDelete("/conversations/{id}", async (
            string id, HttpContext http, IAssistantCallers callers, IConversationStore store, IConversationEventBus bus,
            IOptions<AssistantConsumerOptions> consumer, CancellationToken ct) =>
        {
            if (callers.Caller(http) is not { } caller)
                return Results.Unauthorized();

            var own = callers.OwnChat(caller, id);
            await store.SoftDeleteAsync(consumer.Value.Consumer, own.Key, ct);
            bus.Publish(caller.OwnerKey, new ConversationEvent(
                ConversationStream.Deleted,
                new ConversationChanged(own.ChatId ?? string.Empty, ConversationEventsExtensions.OriginOf(http))));
            return Results.NoContent();
        });

        // How the caller judged one of their own answers — the only signal in the record that says whether
        // an answer was any good, as opposed to how it ran. The store also checks the turn belongs to the
        // conversation, so neither the route nor the id reaches another person's turn.
        var feedback = routes.MapPost("/conversations/{id}/turns/{turnId:long}/feedback", async (
            string id,
            long turnId,
            TurnFeedbackRequest request,
            HttpContext http,
            IAssistantCallers callers,
            IConversationStore store,
            IConversationEventBus bus,
            IOptions<AssistantConsumerOptions> consumer,
            CancellationToken ct) =>
        {
            if (callers.Caller(http) is not { } caller)
                return Results.Unauthorized();

            var own = callers.OwnChat(caller, id);

            // A null rating withdraws a verdict already left; anything else must name one of the two.
            TurnFeedbackRating? rating;
            switch (request.Rating?.ToLowerInvariant())
            {
                case "up": rating = TurnFeedbackRating.Up; break;
                case "down": rating = TurnFeedbackRating.Down; break;
                case null or "": rating = null; break;
                default: return Results.BadRequest(new { error = "rating must be 'up', 'down', or null." });
            }

            // A note explains a thumbs-down. Kept on a thumbs-up it would record a complaint against an
            // answer the person said was fine.
            var note = rating == TurnFeedbackRating.Down ? request.Note : null;

            if (!await store.SetTurnFeedbackAsync(consumer.Value.Consumer, own.Key, turnId, rating, note, ct))
                return Results.NotFound(new { error = "unknown turn." });

            // Sent to every one of the caller's streams, not only the attached ones: a turn id addresses one
            // bubble wherever it is rendered.
            bus.Publish(caller.OwnerKey, new ConversationEvent(
                ConversationStream.Feedback,
                new FeedbackChanged(
                    own.ChatId ?? string.Empty,
                    ConversationEventsExtensions.OriginOf(http),
                    turnId,
                    rating switch { TurnFeedbackRating.Up => "up", TurnFeedbackRating.Down => "down", _ => null },
                    note)));
            return Results.NoContent();
        });

        // Summarise a conversation in place to free the context window. Addressed as a turn addresses it, so
        // a relayed request compacts the conversation it speaks into. Non-destructive: a checkpoint is
        // appended. Too little history to be worth a model round-trip answers Compacted=false, untouched; a
        // model failure is a 502 and the history is left as it was.
        var compact = routes.MapPost("/conversations/{id}/compact", async (
            string id,
            HttpContext http,
            IAssistantCallers callers,
            IConversationCompactor compactor,
            IConversationEventBus bus,
            IOptions<AssistantConsumerOptions> consumer,
            CancellationToken ct) =>
        {
            if (callers.Caller(http) is not { } caller)
                return Results.Unauthorized();

            var conversation = callers.Conversation(http, caller, id);
            var result = await compactor.CompactAsync(consumer.Value.Consumer, conversation.Key, ct);
            if (result.IsFailure)
                return Results.Problem(result.Error, statusCode: StatusCodes.Status502BadGateway);

            var outcome = result.Value!;
            if (outcome.Compacted)
                bus.Publish(caller.OwnerKey, new ConversationEvent(
                    ConversationStream.Activity,
                    new ConversationChanged(conversation.ChatId ?? string.Empty, ConversationEventsExtensions.OriginOf(http))));
            return Results.Ok(new CompactionResultDto(outcome.Compacted, outcome.MessagesCompacted, outcome.Summary));
        });

        return new AssistantConversationEndpoints(list, read, delete, feedback, compact);
    }
}

/// <summary>
/// What a command changed, told to the caller's other open surfaces over <c>GET /events</c>, and a started
/// conversation's row as <c>GET /conversations</c> states it.
/// </summary>
/// <remarks>
/// The switches are re-read rather than assembled from what was just written, and the row is read back from
/// the listing: the frame and a later listing must not be able to disagree.
/// </remarks>
internal sealed class BusConversationEvents(
    IConversationEventBus bus,
    IAssistantCallers callers,
    IConversationStore conversations,
    IOptions<LlmBackendOptions> llm,
    IOptions<AssistantConsumerOptions> consumer) : Commands.IAssistantConversationEvents
{
    public async Task<object?> StartedAsync(
        AssistantCaller caller, AssistantConversation conversation, string? origin, CancellationToken ct)
    {
        var started = conversation.ChatId ?? string.Empty;
        bus.Publish(caller.OwnerKey, new ConversationEvent(
            ConversationStream.Started, new ConversationChanged(started, origin)));

        var chats = callers.ChatsOf(caller);
        var row = (await conversations.ListConversationsAsync(consumer.Value.Consumer, chats, cancellationToken: ct))
            .FirstOrDefault(c => ConversationHistory.ChatIdOf(c.ConversationId, chats) == started);
        return row is null ? null : ConversationHistory.Summary(row, chats, llm.Value.Think);
    }

    public void Changed(AssistantCaller caller, AssistantConversation conversation, string? origin) =>
        bus.Publish(caller.OwnerKey, new ConversationEvent(
            ConversationStream.Activity, new ConversationChanged(conversation.ChatId ?? string.Empty, origin)));

    public async Task SwitchesChangedAsync(
        AssistantCaller caller, AssistantConversation conversation, string? origin, CancellationToken ct)
    {
        var standing = await conversations.GetPreferencesAsync(consumer.Value.Consumer, conversation.Key, ct);
        bus.Publish(caller.OwnerKey, new ConversationEvent(
            ConversationStream.Switches,
            new SwitchesChanged(
                conversation.ChatId ?? string.Empty, origin,
                standing.Think ?? llm.Value.Think,
                standing.Autorun ?? false)));
    }
}
