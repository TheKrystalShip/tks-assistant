using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Attachments;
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
            .WithName("listConversations").PersonReachable().WithTags(Tag)
            .Produces<ConversationList>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest);

        routes.MapPost("/people/{subject}/conversations", StartAsync)
            .WithName("startConversation").PersonReachable().WithTags(Tag)
            .Accepts<StartConversationRequest>(Json)
            .Produces<ConversationInfo>()
            .Produces<ConversationInfo>(StatusCodes.Status201Created)
            .Produces<HarnessError>(StatusCodes.Status400BadRequest);

        routes.MapPost("/people/{subject}/conversations/{id}/branches", BranchAsync)
            .WithName("branchConversation").PersonReachable().WithTags(Tag)
            .Accepts<BranchConversationRequest>(Json)
            .Produces<ConversationInfo>()
            .Produces<ConversationInfo>(StatusCodes.Status201Created)
            .Produces<HarnessError>(StatusCodes.Status400BadRequest)
            .Produces<HarnessError>(StatusCodes.Status404NotFound);

        routes.MapGet("/people/{subject}/conversations/{id}", ReadAsync)
            .WithName("readConversation").PersonReachable().WithTags(Tag)
            .Produces<ConversationHistory>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest);

        routes.MapDelete("/people/{subject}/conversations/{id}", DeleteAsync)
            .WithName("deleteConversation").PersonReachable().WithTags(Tag)
            .Produces(StatusCodes.Status204NoContent)
            .Produces<HarnessError>(StatusCodes.Status400BadRequest);

        routes.MapPost("/people/{subject}/conversations/{id}/turns/{recordId:long}/feedback", FeedbackAsync)
            .WithName("rateTurn").PersonReachable().WithTags(Tag)
            .Accepts<FeedbackRequest>(Json)
            .Produces(StatusCodes.Status204NoContent)
            .Produces<HarnessError>(StatusCodes.Status400BadRequest)
            .Produces<HarnessError>(StatusCodes.Status404NotFound);

        routes.MapPost("/people/{subject}/conversations/{id}/confirmations/{handle}", ConfirmationAsync)
            .WithName("recordConfirmation").WithTags(Tag)
            .Accepts<ConfirmationOutcomePost>(Json)
            .Produces(StatusCodes.Status204NoContent)
            .Produces<HarnessError>(StatusCodes.Status400BadRequest);

        routes.MapGet("/people/{subject}/conversations/{id}/changes", ChangesAsync)
            .WithName("readHeldChanges").WithTags(Tag)
            .Produces<HeldChanges>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest);

        routes.MapGet("/people/{subject}/events", EventsAsync)
            .WithName("personEvents").WithTags("events")
            .Produces<string>(StatusCodes.Status200OK, "text/event-stream")
            .Produces<HarnessError>(StatusCodes.Status400BadRequest);

        routes.MapPost("/people/{subject}/conversations/{id}/compact", CompactAsync)
            .WithName("compactConversation").PersonReachable().WithTags(Tag)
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
        [FromServices] PersonEvents events,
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
        if (created)
            events.Publish(plugin, subject, new ConversationStartedEvent { ConversationId = id });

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

    private static async Task<IResult> BranchAsync(
        string subject,
        string id,
        HttpContext http,
        [FromServices] IConversationStore store,
        [FromServices] PersonEvents events,
        [FromServices] IOptions<LlmBackendOptions> backend)
    {
        if (Blank(subject))
            return NoSubject();

        var request = await HarnessEndpoints.ReadOptionalAsync(http, AgentContractsJsonContext.Default.BranchConversationRequest);
        if (request is null)
            return HarnessEndpoints.Refusal(
                StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "The body is not a branch request.");

        var branchId = request.ConversationId?.Trim();
        if (string.IsNullOrEmpty(branchId))
            branchId = Guid.NewGuid().ToString("N");
        if (branchId.Length > 200 || branchId.Contains('/'))
            return HarnessEndpoints.Refusal(
                StatusCodes.Status400BadRequest, HarnessErrors.BadRequest,
                "conversationId is at most 200 characters and holds no '/'.");

        var plugin = PluginAuthentication.PluginOf(http);
        var outcome = await store.CreateBranchAsync(
            plugin, ConversationKeys.Of(subject, id), ConversationKeys.Of(subject, branchId), request.ThroughRecordId, http.RequestAborted);
        switch (outcome)
        {
            case BranchOutcome.UnknownConversation:
                return HarnessEndpoints.Refusal(StatusCodes.Status404NotFound, HarnessErrors.NotFound, "There is no such conversation.");
            case BranchOutcome.NotATurn:
                return HarnessEndpoints.Refusal(
                    StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "throughRecordId is not a turn the conversation holds.");
            case BranchOutcome.Conflict:
                return HarnessEndpoints.Refusal(
                    StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "conversationId already names a conversation that is not this branch.");
        }

        var branchKey = ConversationKeys.Of(subject, branchId);
        var origin = await store.GetBranchSourceAsync(plugin, branchKey, http.RequestAborted);
        var created = outcome == BranchOutcome.Created;
        if (created)
            events.Publish(plugin, subject, new ConversationStartedEvent
            {
                ConversationId = branchId,
                BranchedFrom = origin is null ? null : OriginOf(origin, subject),
            });

        var row = (await store.ListConversationsAsync(plugin, ConversationKeys.ScopeOf(subject), cancellationToken: http.RequestAborted))
            .FirstOrDefault(r => r.ConversationId == branchKey);
        var info = row is null
            ? new ConversationInfo
            {
                Id = branchId,
                Title = ConversationTitle.NewConversation,
                Think = backend.Value.Think,
                BranchedFrom = origin is null ? null : OriginOf(origin, subject),
            }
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
        [FromServices] TimeProvider clock,
        [FromServices] IOptions<LlmBackendOptions> backend)
    {
        if (Blank(subject))
            return NoSubject();

        var plugin = PluginAuthentication.PluginOf(http);
        var key = ConversationKeys.Of(subject, id);
        var entries = await store.GetHistoryAsync(plugin, key, http.RequestAborted);
        var preferences = await store.GetPreferencesAsync(plugin, key, http.RequestAborted);
        var origin = await store.GetBranchSourceAsync(plugin, key, http.RequestAborted);
        var branches = await store.ListBranchesAsync(plugin, key, http.RequestAborted);
        var now = clock.GetUtcNow();

        return Results.Json(
            new ConversationHistory
            {
                Id = id,
                Entries = [.. entries.Select(e => EntryOf(e, now, subject))],
                Think = preferences.Think ?? backend.Value.Think,
                BranchedFrom = origin is null ? null : OriginOf(origin, subject),
                Branches =
                [
                    .. branches.Select(b => new BranchLink
                    {
                        ConversationId = ConversationKeys.IdOf(subject, b.ConversationId),
                        Title = b.Title,
                        ThroughRecordId = b.ThroughRecordId,
                    }),
                ],
            },
            AgentContractsJsonContext.Default.ConversationHistory);
    }

    // The plugin's own read of what waits on the person: the changes of the conversation nobody decided,
    // oldest first, with the payloads the history leaves out. It is how a plugin reverses a change it no
    // longer holds in memory.
    private static async Task<IResult> ChangesAsync(
        string subject,
        string id,
        HttpContext http,
        [FromServices] IConversationStore store)
    {
        if (Blank(subject))
            return NoSubject();

        var entries = await store.GetHistoryAsync(PluginAuthentication.PluginOf(http), ConversationKeys.Of(subject, id), http.RequestAborted);
        // A change a branch inherits is addressed to the conversation that made it, where its decision is recorded.
        var key = ConversationKeys.Of(subject, id);
        var held = entries
            .Where(e => e.Turn is not null)
            .SelectMany(e => e.Turn!.Tools.Select(t => (Entry: e, Call: t)))
            .Where(p => p.Call.Pending is { IsChange: true, Resolution: null })
            .Select(p => new HeldChange
            {
                Tool = p.Call.Name.Name,
                ConversationId = ConversationKeys.IdOf(subject, p.Entry.HomeConversationId ?? key),
                Confirmation = ConfirmationOf(p.Call.Pending, includePayload: true)!,
            });

        return Results.Json(new HeldChanges { Changes = [.. held] }, AgentContractsJsonContext.Default.HeldChanges);
    }

    private static async Task<IResult> DeleteAsync(
        string subject,
        string id,
        HttpContext http,
        [FromServices] IConversationStore store,
        [FromServices] PersonEvents events)
    {
        if (Blank(subject))
            return NoSubject();

        var plugin = PluginAuthentication.PluginOf(http);
        await store.SoftDeleteAsync(plugin, ConversationKeys.Of(subject, id), http.RequestAborted);
        events.Publish(plugin, subject, new ConversationDeletedEvent { ConversationId = id });
        return Results.NoContent();
    }

    private static async Task<IResult> FeedbackAsync(
        string subject,
        string id,
        long recordId,
        HttpContext http,
        [FromServices] IConversationStore store,
        [FromServices] PersonEvents events)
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
        var plugin = PluginAuthentication.PluginOf(http);
        if (!await store.SetTurnFeedbackAsync(plugin, ConversationKeys.Of(subject, id), recordId, rating, note, http.RequestAborted))
            return HarnessEndpoints.Refusal(StatusCodes.Status404NotFound, HarnessErrors.NotFound, "There is no such turn in the conversation.");

        events.Publish(plugin, subject, new ConversationUpdatedEvent { ConversationId = id, Change = ConversationChanges.Feedback });
        return Results.NoContent();
    }

    private static async Task<IResult> ConfirmationAsync(
        string subject,
        string id,
        string handle,
        HttpContext http,
        [FromServices] IConversationStore store,
        [FromServices] PersonEvents events,
        [FromServices] TimeProvider clock)
    {
        if (Blank(subject))
            return NoSubject();

        var request = await HarnessEndpoints.ReadAsync(http, AgentContractsJsonContext.Default.ConfirmationOutcomePost);
        if (request is null || !ConfirmationStatuses.All.Contains(request.Status))
            return HarnessEndpoints.Refusal(
                StatusCodes.Status400BadRequest, HarnessErrors.BadRequest,
                $"status must be one of {string.Join(", ", ConfirmationStatuses.All)}.");

        var plugin = PluginAuthentication.PluginOf(http);
        await store.RecordConfirmationAsync(
            plugin, ConversationKeys.Of(subject, id), handle, request.Status, request.Result, http.RequestAborted);
        events.Publish(plugin, subject, new ConfirmationResolvedEvent
        {
            ConversationId = id,
            Handle = handle,
            Resolution = new Agent.Contracts.ConfirmationResolution { Status = request.Status, Result = request.Result, At = clock.GetUtcNow() },
        });
        return Results.NoContent();
    }

    private static async Task EventsAsync(
        string subject, HttpContext http, [FromServices] PersonEvents events, [FromServices] IOptions<HarnessOptions> options)
    {
        if (Blank(subject))
        {
            var refusal = NoSubject();
            await refusal.ExecuteAsync(http);
            return;
        }

        // `after` names the last event the reader has; a browser's EventSource sends the same thing as Last-Event-ID.
        var named = http.Request.Query["after"].ToString();
        if (named.Length == 0)
            named = http.Request.Headers["Last-Event-ID"].ToString();
        var after = long.TryParse(named, out var parsed) && parsed > 0 ? parsed : 0;

        await TurnStream.WriteAsync(
            http, events.Follow(PluginAuthentication.PluginOf(http), subject), after, options.Value.Heartbeat);
    }

    private static async Task<IResult> CompactAsync(
        string subject,
        string id,
        HttpContext http,
        [FromServices] ProfileRegistry registry,
        [FromServices] IConversationCompactor compactor,
        [FromServices] PersonEvents events)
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

        if (result.Value!.Compacted)
            events.Publish(plugin, subject, new ConversationUpdatedEvent { ConversationId = id, Change = ConversationChanges.Compacted });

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
        BranchedFrom = row.BranchedFrom is { } origin ? OriginOf(origin, subject) : null,
    };

    // The parent of a branch as the wire gives it. A deleted parent is named by nothing: its id and title are
    // empty, so a surface cannot link to it, and Deleted says why.
    internal static Agent.Contracts.BranchOrigin OriginOf(Llm.Models.BranchSource origin, string subject) => new()
    {
        ConversationId = origin.ParentDeleted ? "" : ConversationKeys.IdOf(subject, origin.ParentConversationId),
        Title = origin.ParentDeleted ? "" : origin.ParentTitle,
        Deleted = origin.ParentDeleted,
        ThroughRecordId = origin.ThroughRecordId,
    };

    internal static HistoryEntry EntryOf(ConversationEntry entry, DateTimeOffset now, string subject) =>
        entry.Kind == ConversationEntryKind.Checkpoint
            ? new HistoryEntry
            {
                Kind = "checkpoint",
                CreatedAt = entry.CreatedAt,
                CheckpointSummary = entry.CheckpointSummary,
                ConversationId = entry.HomeConversationId is { } cp ? ConversationKeys.IdOf(subject, cp) : null,
            }
            : new HistoryEntry
            {
                Kind = "turn",
                ConversationId = entry.HomeConversationId is { } home ? ConversationKeys.IdOf(subject, home) : null,
                CreatedAt = entry.CreatedAt,
                StartedAt = entry.Turn!.StartedAt,
                RecordId = entry.Id,
                Turn = TurnOf(entry.Turn, now),
                Feedback = entry.Feedback is { } f
                    ? new HistoryFeedback { Rating = f.Rating.ToString().ToLowerInvariant(), Note = f.Note, At = f.At }
                    : null,
            };

    private static HistoryTurn TurnOf(ConversationTurnRecord turn, DateTimeOffset now) => new()
    {
        Prompt = turn.UserPrompt,
        Attachments = turn.Attachments is { } attached ? [.. attached.Select(AttachmentEndpoints.InfoOf)] : [],
        Final = turn.Final,
        Think = turn.Think,
        Thinking = turn.Thinking,
        Tools =
        [
            .. turn.Tools.Select(call => new HistoryTool
            {
                Tool = call.Name.Name,
                Arguments = call.Arguments,
                Title = call.Title,
                Class = call.Kind,
                Summary = call.Summary,
                Outcome = call.Outcome,
                Card = call.Card,
                IsError = call.IsError,
                DurationMs = call.DurationMs,
                Confirmation = ConfirmationOf(call.Pending),
                Permission = PermissionOf(call.Permission),
            }),
        ],
        Usage = TurnManager.UsageOf(turn.Usage),
        Outcome = turn.Outcome switch
        {
            TurnOutcome.CapHit => "capHit",
            var other => other.ToString().ToLowerInvariant(),
        },
    };

    /// <summary>The wire form of a recorded change, with how it ended when it has.</summary>
    internal static Agent.Contracts.PendingConfirmation? ConfirmationOf(
        Llm.Models.PendingConfirmation? pending, bool includePayload = false) =>
        pending is null
            ? null
            : new Agent.Contracts.PendingConfirmation
            {
                Handle = pending.Handle,
                Kind = pending.Kind,
                Edits = pending.Edits is { Count: > 0 } edits
                    ? [.. edits.Select(e => new Agent.Contracts.ChangeEdit { Path = e.Path, Before = e.Before, After = e.After, StartLine = e.StartLine })]
                    : null,
                Verb = pending.Verb,
                Subject = pending.Subject,
                Target = pending.Target,
                Summary = pending.Summary,
                ExpiresAt = pending.ExpiresAt,
                Payload = includePayload ? pending.Payload : null,
                Resolution = pending.Resolution is { } r
                    ? new Agent.Contracts.ConfirmationResolution { Status = r.Status, Result = r.Result, At = r.At }
                    : null,
            };

    /// <summary>The wire form of what a recorded call asked the person and how they answered.</summary>
    internal static PermissionOutcome? PermissionOf(Llm.Models.ToolPermission? asked) =>
        asked is null
            ? null
            : new PermissionOutcome
            {
                Request = new PermissionRequest
                {
                    RequestId = asked.RequestId,
                    Permission = asked.Permission,
                    Patterns = asked.Patterns,
                    Title = asked.Title,
                    Summary = asked.Summary,
                    Edits = asked.Edits is { Count: > 0 } edits
                        ? [.. edits.Select(e => new Agent.Contracts.ChangeEdit { Path = e.Path, Before = e.Before, After = e.After, StartLine = e.StartLine })]
                        : null,
                },
                Reply = asked.Reply,
                Message = asked.Message,
            };

    private static bool Blank(string value) => string.IsNullOrWhiteSpace(value);

    private static IResult NoSubject() =>
        HarnessEndpoints.Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "The person's subject is required.");
}
