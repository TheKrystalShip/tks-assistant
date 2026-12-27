using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Attachments;
using TheKrystalShip.Harness.Callers;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Harness.Turns;
using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

using static TheKrystalShip.Harness.Conversations.ConversationShapes;

namespace TheKrystalShip.Harness.Conversations;

/// <summary>
/// A person's conversations under the calling plugin: listing, starting, reading, hiding, rating a turn
/// and compacting. The caller names the person by subject and the plugin in its header. A conversation is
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

        routes.MapPost("/people/{subject}/conversations/{id}/branches", BranchAsync)
            .WithName("branchConversation").WithTags(Tag)
            .Accepts<BranchConversationRequest>(Json)
            .Produces<ConversationInfo>()
            .Produces<ConversationInfo>(StatusCodes.Status201Created)
            .Produces<HarnessError>(StatusCodes.Status400BadRequest)
            .Produces<HarnessError>(StatusCodes.Status404NotFound);

        routes.MapGet("/people/{subject}/conversations/{id}", ReadAsync)
            .WithName("readConversation").WithTags(Tag)
            .Produces<ConversationHistory>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest);

        routes.MapGet("/people/{subject}/conversations/{id}/settings", SettingsAsync)
            .WithName("conversationSettings").WithTags(Tag)
            .Produces<ConversationSettings>();

        routes.MapGet("/people/{subject}/conversations/{id}/context", ContextAsync)
            .WithName("readConversationContext").WithTags(Tag)
            .Produces<ContextBreakdown>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest)
            .Produces<HarnessError>(StatusCodes.Status503ServiceUnavailable);

        routes.MapPost("/people/{subject}/conversations/{id}/warm", WarmAsync)
            .WithName("warmConversation").WithTags(Tag)
            .Produces<ConversationWarming>(StatusCodes.Status202Accepted)
            .Produces<HarnessError>(StatusCodes.Status400BadRequest)
            .Produces<HarnessError>(StatusCodes.Status503ServiceUnavailable);

        routes.MapPatch("/people/{subject}/conversations/{id}", NameAsync)
            .WithName("nameConversation").WithTags(Tag)
            .Accepts<ConversationPatch>(Json)
            .Produces(StatusCodes.Status204NoContent)
            .Produces<HarnessError>(StatusCodes.Status400BadRequest)
            .Produces<HarnessError>(StatusCodes.Status404NotFound);

        routes.MapGet("/people/{subject}/conversations/{id}/shell", ShellCommands)
            .WithName("shellCommands").WithTags(Tag)
            .Produces<ShellCommandList>();

        routes.MapGet("/people/{subject}/conversations/{id}/shell/{commandId}", ShellOutput)
            .WithName("shellOutput").WithTags(Tag)
            .Produces<ShellOutputPart>()
            .Produces<HarnessError>(StatusCodes.Status404NotFound);

        routes.MapDelete("/people/{subject}/conversations/{id}/shell/{commandId}", StopShellCommandAsync)
            .WithName("stopShellCommand").WithTags(Tag)
            .Produces(StatusCodes.Status204NoContent)
            .Produces<HarnessError>(StatusCodes.Status404NotFound);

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

        routes.MapPost("/people/{subject}/conversations/{id}/confirmations/{handle}", ConfirmationAsync)
            .WithName("recordConfirmation").WithTags(Tag)
            .Accepts<ConfirmationOutcomePost>(Json)
            .Produces<Agent.Contracts.ConfirmationResolution>()
            .Produces(StatusCodes.Status204NoContent)
            .Produces<HarnessError>(StatusCodes.Status400BadRequest)
            .Produces<HarnessError>(StatusCodes.Status404NotFound);

        routes.MapGet("/people/{subject}/conversations/{id}/changes", ChangesAsync)
            .WithName("readHeldChanges").WithTags(Tag)
            .Produces<HeldChanges>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest);

        routes.MapGet("/people/{subject}/events", EventsAsync)
            .WithName("personEvents").WithTags("events")
            .Produces<string>(StatusCodes.Status200OK, "text/event-stream")
            .Produces<HarnessError>(StatusCodes.Status400BadRequest);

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
        [FromServices] LocalHarness harness)
    {
        if (Blank(subject))
            return NoSubject();

        var list = await harness.ListConversationsAsync(
            AgentScope.AgentOf(http), subject, includeHidden: false, http.RequestAborted);
        return list.Refusal is { } refusal
            ? HarnessEndpoints.Refusal(refusal)
            : Results.Json(list.Value!, AgentContractsJsonContext.Default.ConversationList);
    }

    private static async Task<IResult> SettingsAsync(string subject, string id, HttpContext http, [FromServices] LocalHarness harness) =>
        Results.Json(
            await harness.ReadSettingsAsync(AgentScope.AgentOf(http), subject, id, http.RequestAborted),
            AgentContractsJsonContext.Default.ConversationSettings);

    private static async Task<IResult> StartAsync(
        string subject,
        HttpContext http,
        [FromServices] IConversationStore store,
        [FromServices] LocalHarness harness,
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

        var plugin = AgentScope.AgentOf(http);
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
        [FromServices] LocalHarness harness)
    {
        if (Blank(subject))
            return NoSubject();

        var request = await HarnessEndpoints.ReadOptionalAsync(http, AgentContractsJsonContext.Default.BranchConversationRequest);
        if (request is null)
            return HarnessEndpoints.Refusal(
                StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "The body is not a branch request.");

        var branched = await harness.BranchConversationAsync(AgentScope.AgentOf(http), subject, id, request, http.RequestAborted);
        if (branched.Refusal is { } refusal)
            return HarnessEndpoints.Refusal(refusal);
        return Results.Json(
            branched.Value!.Conversation,
            AgentContractsJsonContext.Default.ConversationInfo,
            statusCode: branched.Value.Created ? StatusCodes.Status201Created : StatusCodes.Status200OK);
    }

    private static async Task<IResult> ReadAsync(
        string subject,
        string id,
        HttpContext http,
        [FromServices] LocalHarness harness,
        [FromServices] TimeProvider clock)
    {
        if (Blank(subject))
            return NoSubject();

        var read = await harness.ReadConversationAsync(
            AgentScope.AgentOf(http), subject, id, clock.GetUtcNow(), http.RequestAborted);
        return read.Refusal is { } refusal
            ? HarnessEndpoints.Refusal(refusal)
            : Results.Json(read.Value!, AgentContractsJsonContext.Default.ConversationHistory);
    }

    // What fills the conversation's context window now, itemized: the running turn's request, or the next turn's.
    private static async Task<IResult> ContextAsync(
        string subject,
        string id,
        HttpContext http,
        [FromServices] LocalHarness harness)
    {
        if (Blank(subject))
            return NoSubject();

        var read = await harness.ReadContextAsync(AgentScope.AgentOf(http), subject, id, http.RequestAborted);
        return read.Refusal is { } refusal
            ? HarnessEndpoints.Refusal(refusal)
            : Results.Json(read.Value!, AgentContractsJsonContext.Default.ContextBreakdown);
    }

    // Reads the conversation's next request ahead of the person's message; the reading runs on after the answer.
    private static async Task<IResult> WarmAsync(
        string subject,
        string id,
        HttpContext http,
        [FromServices] LocalHarness harness)
    {
        if (Blank(subject))
            return NoSubject();

        var warm = await harness.WarmConversationAsync(AgentScope.AgentOf(http), subject, id, http.RequestAborted);
        return warm.Refusal is { } refusal
            ? HarnessEndpoints.Refusal(refusal)
            : Results.Json(warm.Value!, AgentContractsJsonContext.Default.ConversationWarming, statusCode: StatusCodes.Status202Accepted);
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

        var entries = await store.GetHistoryAsync(AgentScope.AgentOf(http), ConversationKeys.Of(subject, id), http.RequestAborted);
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

    private static async Task<IResult> NameAsync(string subject, string id, HttpContext http, [FromServices] LocalHarness harness)
    {
        var patch = await HarnessEndpoints.ReadAsync(http, AgentContractsJsonContext.Default.ConversationPatch);
        return patch?.Title is not { } title
            ? HarnessEndpoints.Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "The body gives a title: { \"title\": \"Date parser\" }.")
            : HarnessEndpoints.NoContentOr(await harness.NameConversationAsync(AgentScope.AgentOf(http), subject, id, title, http.RequestAborted));
    }

    private static IResult ShellCommands(string subject, string id, HttpContext http, [FromServices] LocalHarness harness) =>
        Results.Json(harness.ShellCommands(AgentScope.AgentOf(http), subject, id), AgentContractsJsonContext.Default.ShellCommandList);

    private static IResult ShellOutput(
        string subject, string id, string commandId, HttpContext http, [FromServices] LocalHarness harness, long after = 0)
    {
        var part = harness.ShellOutput(AgentScope.AgentOf(http), subject, id, commandId, after);
        return part.Refusal is { } refusal
            ? HarnessEndpoints.Refusal(refusal)
            : Results.Json(part.Value!, AgentContractsJsonContext.Default.ShellOutputPart);
    }

    private static async Task<IResult> StopShellCommandAsync(
        string subject, string id, string commandId, HttpContext http, [FromServices] LocalHarness harness) =>
        HarnessEndpoints.NoContentOr(await harness.StopShellCommandAsync(AgentScope.AgentOf(http), subject, id, commandId));

    private static async Task<IResult> DeleteAsync(
        string subject,
        string id,
        HttpContext http,
        [FromServices] LocalHarness harness)
    {
        if (Blank(subject))
            return NoSubject();

        return HarnessEndpoints.NoContentOr(
            await harness.DeleteConversationAsync(AgentScope.AgentOf(http), subject, id, http.RequestAborted));
    }

    private static async Task<IResult> FeedbackAsync(
        string subject,
        string id,
        long recordId,
        HttpContext http,
        [FromServices] LocalHarness harness)
    {
        if (Blank(subject))
            return NoSubject();

        var request = await HarnessEndpoints.ReadOptionalAsync(http, AgentContractsJsonContext.Default.FeedbackRequest);
        if (request is null)
            return HarnessEndpoints.Refusal(
                StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "The body is not a feedback request.");

        return HarnessEndpoints.NoContentOr(
            await harness.RateTurnAsync(AgentScope.AgentOf(http), subject, id, recordId, request, http.RequestAborted));
    }

    // A decision acts on the change: keeping it records that, undoing it calls its undo on the agent's server as the person.
    // A status alone records an outcome the caller already brought about, as an app that embeds the harness does.
    private static async Task<IResult> ConfirmationAsync(
        string subject,
        string id,
        string handle,
        HttpContext http,
        [FromServices] LocalHarness harness)
    {
        if (Blank(subject))
            return NoSubject();

        var request = await HarnessEndpoints.ReadAsync(http, AgentContractsJsonContext.Default.ConfirmationOutcomePost);
        var plugin = AgentScope.AgentOf(http);
        if (request?.Decision is { } decision)
        {
            var decided = await harness.DecideChangeAsync(plugin, subject, id, handle, decision, http.RequestAborted, request.TimeZone);
            return decided.Refusal is { } refusal
                ? HarnessEndpoints.Refusal(refusal)
                : Results.Json(decided.Value!, AgentContractsJsonContext.Default.ConfirmationResolution);
        }

        if (request is null || !ConfirmationStatuses.All.Contains(request.Status))
            return HarnessEndpoints.Refusal(
                StatusCodes.Status400BadRequest, HarnessErrors.BadRequest,
                $"decision is one of {string.Join(", ", ConfirmationDecisions.All)}, or status is one of {string.Join(", ", ConfirmationStatuses.All)}.");

        await harness.RecordChangeAsync(plugin, subject, id, handle, request.Status, request.Result, http.RequestAborted);
        return Results.NoContent();
    }

    private static async Task EventsAsync(
        string subject, HttpContext http, [FromServices] PersonEvents events, [FromServices] IOptions<HarnessOptions> options,
        [FromServices] IHostApplicationLifetime lifetime)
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

        // A reader that sends watch=1 only watches the log; the front keeps one open for each person it serves.
        var watching = http.Request.Query["watch"].ToString() is "1" or "true";
        await TurnStream.WriteAsync(
            http, events.Follow(AgentScope.AgentOf(http), subject), after, options.Value.Heartbeat, surface: !watching,
            until: lifetime.ApplicationStopping);
    }

    private static async Task<IResult> CompactAsync(
        string subject,
        string id,
        HttpContext http,
        [FromServices] LocalHarness harness)
    {
        if (Blank(subject))
            return NoSubject();

        var request = await HarnessEndpoints.ReadAsync(http, AgentContractsJsonContext.Default.CompactRequest);
        var compacted = await harness.CompactAsync(
            AgentScope.AgentOf(http), subject, id, request?.ProfileHash ?? "", http.RequestAborted);
        return compacted.Refusal is { } refusal
            ? HarnessEndpoints.Refusal(refusal)
            : Results.Json(compacted.Value!, AgentContractsJsonContext.Default.CompactionResult);
    }

    private static bool Blank(string value) => string.IsNullOrWhiteSpace(value);

    private static IResult NoSubject() =>
        HarnessEndpoints.Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "The person's subject is required.");
}
