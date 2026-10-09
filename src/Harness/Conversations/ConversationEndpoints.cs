using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Auth;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Harness.Turns;
using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Conversations;

/// <summary>
/// A person's conversations under the calling plugin: listing, starting, reading, hiding, rating a turn
/// and compacting. The plugin names the person by subject; the key names the plugin. A conversation is
/// filed under both (<see cref="ConversationKeys"/>), so an id in a route can only reach a conversation
/// of that plugin and person.
/// </summary>
internal static class ConversationEndpoints
{
    public static void MapConversations(this IEndpointRouteBuilder routes)
    {
        const string Json = "application/json";
        const string Tag = "conversations";

        routes.MapGet("/people/{subject}/conversations", ListAsync)
            .WithName("listConversations").WithTags(Tag)
            .Produces<ConversationList>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest);

        routes.MapPost("/people/{subject}/conversations", StartAsync)
            .WithName("startConversation").WithTags(Tag)
            .Accepts<StartConversationRequest>(Json)
            .Produces<ConversationInfo>()
            .Produces<ConversationInfo>(StatusCodes.Status201Created)
            .Produces<HarnessError>(StatusCodes.Status400BadRequest);

        routes.MapGet("/people/{subject}/conversations/{id}", ReadAsync)
            .WithName("readConversation").WithTags(Tag)
            .Produces<ConversationHistory>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest);

        routes.MapDelete("/people/{subject}/conversations/{id}", DeleteAsync)
            .WithName("deleteConversation").WithTags(Tag)
            .Produces(StatusCodes.Status204NoContent)
            .Produces<HarnessError>(StatusCodes.Status400BadRequest);

        routes.MapPost("/people/{subject}/conversations/{id}/turns/{recordId:long}/feedback", FeedbackAsync)
            .WithName("rateTurn").WithTags(Tag)
            .Accepts<FeedbackRequest>(Json)
            .Produces(StatusCodes.Status204NoContent)
            .Produces<HarnessError>(StatusCodes.Status400BadRequest)
            .Produces<HarnessError>(StatusCodes.Status404NotFound);

        routes.MapPost("/people/{subject}/conversations/{id}/compact", CompactAsync)
            .WithName("compactConversation").WithTags(Tag)
            .Accepts<CompactRequest>(Json)
            .Produces<CompactionResult>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest)
            .Produces<HarnessError>(StatusCodes.Status409Conflict)
            .Produces<HarnessError>(StatusCodes.Status503ServiceUnavailable);
    }

    // ---- handlers -----------------------------------------------------------------------------

    private static async Task<IResult> ListAsync(
        string subject,
        HttpContext http,
        [FromServices] IConversationStore store,
        [FromServices] IOptions<LlmBackendOptions> backend)
    {
        if (Blank(subject))
            return NoSubject();

        var plugin = PluginAuthentication.PluginOf(http);
        var rows = await store.ListConversationsAsync(plugin, ConversationKeys.ScopeOf(subject), cancellationToken: http.RequestAborted);
        return Results.Json(
            new ConversationList { Conversations = [.. rows.Select(r => InfoOf(r, subject, backend.Value.Think))] },
            AgentContractsJsonContext.Default.ConversationList);
    }

    private static async Task<IResult> StartAsync(
        string subject,
        HttpContext http,
        [FromServices] IConversationStore store,
        [FromServices] IOptions<LlmBackendOptions> backend)
    {
        if (Blank(subject))
            return NoSubject();

        var request = await HarnessEndpoints.ReadOptionalAsync(http, AgentContractsJsonContext.Default.StartConversationRequest);
        if (request is null)
            return HarnessEndpoints.Refusal(
                StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "The body is not a conversation request.");

        var id = request.ConversationId?.Trim();
        if (string.IsNullOrEmpty(id))
            id = Guid.NewGuid().ToString("N");
        if (id.Length > 200 || id.Contains('/'))
            return HarnessEndpoints.Refusal(
                StatusCodes.Status400BadRequest, HarnessErrors.BadRequest,
                "conversationId is at most 200 characters and holds no '/'.");

        var plugin = PluginAuthentication.PluginOf(http);
        var key = ConversationKeys.Of(subject, id);
        var created = await store.CreateConversationAsync(plugin, key, http.RequestAborted);

        var row = (await store.ListConversationsAsync(plugin, ConversationKeys.ScopeOf(subject), cancellationToken: http.RequestAborted))
            .FirstOrDefault(r => r.ConversationId == key);
        var info = row is null
            ? new ConversationInfo { Id = id, Title = ConversationTitle.NewConversation, Think = backend.Value.Think }
            : InfoOf(row, subject, backend.Value.Think);

        return Results.Json(
            info,
            AgentContractsJsonContext.Default.ConversationInfo,
            statusCode: created ? StatusCodes.Status201Created : StatusCodes.Status200OK);
    }

    private static async Task<IResult> ReadAsync(
        string subject,
        string id,
        HttpContext http,
        [FromServices] IConversationStore store,
        [FromServices] IOptions<LlmBackendOptions> backend)
    {
        if (Blank(subject))
            return NoSubject();

        var plugin = PluginAuthentication.PluginOf(http);
        var key = ConversationKeys.Of(subject, id);
        var entries = await store.GetHistoryAsync(plugin, key, http.RequestAborted);
        var preferences = await store.GetPreferencesAsync(plugin, key, http.RequestAborted);

        return Results.Json(
            new ConversationHistory
            {
                Id = id,
                Entries = [.. entries.Select(EntryOf)],
                Think = preferences.Think ?? backend.Value.Think,
            },
            AgentContractsJsonContext.Default.ConversationHistory);
    }

    private static async Task<IResult> DeleteAsync(
        string subject, string id, HttpContext http, [FromServices] IConversationStore store)
    {
        if (Blank(subject))
            return NoSubject();

        await store.SoftDeleteAsync(
            PluginAuthentication.PluginOf(http), ConversationKeys.Of(subject, id), http.RequestAborted);
        return Results.NoContent();
    }

    private static async Task<IResult> FeedbackAsync(
        string subject, string id, long recordId, HttpContext http, [FromServices] IConversationStore store)
    {
        if (Blank(subject))
            return NoSubject();

        var request = await HarnessEndpoints.ReadOptionalAsync(http, AgentContractsJsonContext.Default.FeedbackRequest);
        if (request is null)
            return HarnessEndpoints.Refusal(
                StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "The body is not a feedback request.");

        // No rating withdraws a verdict already left; anything else must name one of the two.
        TurnFeedbackRating? rating;
        switch (request.Rating?.Trim().ToLowerInvariant())
        {
            case "up": rating = TurnFeedbackRating.Up; break;
            case "down": rating = TurnFeedbackRating.Down; break;
            case null or "": rating = null; break;
            default:
                return HarnessEndpoints.Refusal(
                    StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "rating must be 'up', 'down' or absent.");
        }

        // A note explains a thumbs-down. Kept on a thumbs-up it would record a complaint against an
        // answer the person said was fine.
        var note = rating == TurnFeedbackRating.Down ? request.Note : null;

        // The store checks the turn belongs to the conversation, so the id cannot reach another person's.
        return await store.SetTurnFeedbackAsync(
                PluginAuthentication.PluginOf(http), ConversationKeys.Of(subject, id), recordId, rating, note, http.RequestAborted)
            ? Results.NoContent()
            : HarnessEndpoints.Refusal(StatusCodes.Status404NotFound, HarnessErrors.NotFound, "There is no such turn in the conversation.");
    }

    private static async Task<IResult> CompactAsync(
        string subject,
        string id,
        HttpContext http,
        [FromServices] ProfileRegistry registry,
        [FromServices] IConversationCompactor compactor)
    {
        if (Blank(subject))
            return NoSubject();

        var request = await HarnessEndpoints.ReadAsync(http, AgentContractsJsonContext.Default.CompactRequest);
        if (request is null || string.IsNullOrWhiteSpace(request.ProfileHash))
            return HarnessEndpoints.Refusal(
                StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "profileHash is required.");

        var plugin = PluginAuthentication.PluginOf(http);
        if (registry.Find(plugin, request.ProfileHash) is not { } profile)
            return HarnessEndpoints.Refusal(StatusCodes.Status409Conflict, HarnessErrors.ProfileUnknown);

        var result = await compactor.CompactAsync(plugin, ConversationKeys.Of(subject, id), profile.Family, http.RequestAborted);
        if (result.IsFailure)
            return HarnessEndpoints.Refusal(StatusCodes.Status503ServiceUnavailable, HarnessErrors.BackendUnavailable, result.Error);

        return Results.Json(ResultOf(result.Value!), AgentContractsJsonContext.Default.CompactionResult);
    }

    // ---- shapes -------------------------------------------------------------------------------

    internal static CompactionResult ResultOf(CompactionOutcome outcome) => new()
    {
        Compacted = outcome.Compacted,
        MessagesCompacted = outcome.MessagesCompacted,
        Summary = outcome.Summary,
    };

    internal static ConversationInfo InfoOf(ConversationSummary row, string subject, bool thinkDefault) => new()
    {
        Id = ConversationKeys.IdOf(subject, row.ConversationId),
        Title = row.Title,
        CreatedAt = row.CreatedAt,
        LastActivityAt = row.LastActivityAt,
        TurnCount = row.TurnCount,
        Think = row.Preferences.Think ?? thinkDefault,
    };

    private static HistoryEntry EntryOf(ConversationEntry entry) =>
        entry.Kind == ConversationEntryKind.Checkpoint
            ? new HistoryEntry { Kind = "checkpoint", CreatedAt = entry.CreatedAt, CheckpointSummary = entry.CheckpointSummary }
            : new HistoryEntry
            {
                Kind = "turn",
                CreatedAt = entry.CreatedAt,
                StartedAt = entry.Turn!.StartedAt,
                RecordId = entry.Id,
                Turn = TurnOf(entry.Turn),
                Feedback = entry.Feedback is { } f
                    ? new HistoryFeedback { Rating = f.Rating.ToString().ToLowerInvariant(), Note = f.Note, At = f.At }
                    : null,
            };

    private static HistoryTurn TurnOf(ConversationTurnRecord turn) => new()
    {
        Prompt = turn.UserPrompt,
        Final = turn.Final,
        Think = turn.Think,
        Thinking = turn.Thinking,
        Tools =
        [
            .. turn.Tools.Select(call => new HistoryTool
            {
                Tool = call.Name.Name,
                Arguments = call.Arguments,
                Summary = call.Summary,
                Card = call.Card,
                IsError = call.IsError,
                DurationMs = call.DurationMs,
            }),
        ],
        Usage = TurnManager.UsageOf(turn.Usage),
        Outcome = turn.Outcome switch
        {
            TurnOutcome.CapHit => "capHit",
            var other => other.ToString().ToLowerInvariant(),
        },
    };

    private static bool Blank(string value) => string.IsNullOrWhiteSpace(value);

    private static IResult NoSubject() =>
        HarnessEndpoints.Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "The person's subject is required.");
}
