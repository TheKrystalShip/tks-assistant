using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Callers;

namespace TheKrystalShip.Harness.Turns;

/// <summary>
/// A person's turns that have not ended, seen from a surface that did not open them: listed, followed frame
/// by frame with the turn's own stream, or cancelled. The plugin names the person by subject, and a turn is
/// reached only through the person who opened it: another person's turn answers as an unknown one does.
/// </summary>
internal static class PersonTurnEndpoints
{
    public static void MapPersonTurns(this IEndpointRouteBuilder routes)
    {
        const string Tag = "turns";

        routes.MapGet("/people/{subject}/turns", List)
            .WithName("personTurns").WithTags(Tag)
            .Produces<RunningTurns>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest);

        routes.MapGet("/people/{subject}/turns/{turnId}/events", EventsAsync)
            .WithName("personTurnEvents").WithTags(Tag)
            .Produces<string>(StatusCodes.Status200OK, "text/event-stream")
            .Produces<HarnessError>(StatusCodes.Status404NotFound);

        routes.MapGet("/people/{subject}/conversations/{id}/inbox", Inbox)
            .WithName("conversationInbox").WithTags(InboxTag)
            .Produces<ConversationInbox>();

        routes.MapPatch("/people/{subject}/conversations/{id}/inbox/{inputId}", ChangeInputAsync)
            .WithName("changeInput").WithTags(InboxTag)
            .Accepts<InboxDeliveryPatch>("application/json")
            .Produces(StatusCodes.Status204NoContent)
            .Produces<HarnessError>(StatusCodes.Status400BadRequest)
            .Produces<HarnessError>(StatusCodes.Status404NotFound);

        // Cancelling what the inbox no longer holds (delivered, or cancelled already) changes nothing, as in OpenCode.
        routes.MapDelete("/people/{subject}/conversations/{id}/inbox/{inputId}", CancelInput)
            .WithName("cancelInput").WithTags(InboxTag)
            .Produces(StatusCodes.Status204NoContent);
    }

    private const string InboxTag = "inbox";

    private static IResult Inbox(string subject, string id, HttpContext http, [FromServices] TurnManager turns) =>
        Results.Json(
            new ConversationInbox { Inputs = turns.InboxOf(AgentScope.AgentOf(http), subject, id) },
            AgentContractsJsonContext.Default.ConversationInbox);

    private static async Task<IResult> ChangeInputAsync(
        string subject, string id, string inputId, HttpContext http, [FromServices] TurnManager turns)
    {
        var patch = await HarnessEndpoints.ReadAsync(http, AgentContractsJsonContext.Default.InboxDeliveryPatch);
        if (patch is null || !InputDeliveries.IsKnown(patch.Delivery))
            return HarnessEndpoints.Refusal(
                StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "The delivery is steer or queue.");

        return turns.ChangeInput(AgentScope.AgentOf(http), subject, id, inputId, patch.Delivery)
            ? Results.NoContent()
            : HarnessEndpoints.Refusal(StatusCodes.Status404NotFound, HarnessErrors.InputUnknown);
    }

    private static IResult CancelInput(string subject, string id, string inputId, HttpContext http, [FromServices] TurnManager turns)
    {
        turns.CancelInput(AgentScope.AgentOf(http), subject, id, inputId);
        return Results.NoContent();
    }

    private static IResult List(string subject, HttpContext http, [FromServices] LocalHarness harness) =>
        string.IsNullOrWhiteSpace(subject)
            ? HarnessEndpoints.Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "The person's subject is required.")
            : Results.Json(harness.RunningTurnsOf(AgentScope.AgentOf(http), subject), AgentContractsJsonContext.Default.RunningTurns);

    private static async Task<IResult> EventsAsync(
        string subject, string turnId, HttpContext http,
        [FromServices] LocalHarness harness, [FromServices] IOptions<HarnessOptions> options)
    {
        if (harness.FindOf(AgentScope.AgentOf(http), subject, turnId) is not { } turn)
            return HarnessEndpoints.Refusal(StatusCodes.Status404NotFound, HarnessErrors.TurnUnknown);

        var named = http.Request.Query["after"].ToString();
        if (named.Length == 0)
            named = http.Request.Headers["Last-Event-ID"].ToString();
        var after = long.TryParse(named, out var parsed) && parsed > 0 ? parsed : 0;

        await TurnStream.WriteAsync(http, turn, after, options.Value.Heartbeat);
        return Results.Empty;
    }
}
