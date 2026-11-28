using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Auth;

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

        routes.MapGet("/people/{subject}/turns", ListAsync)
            .WithName("personTurns").WithTags(Tag)
            .Produces<RunningTurns>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest);

        routes.MapGet("/people/{subject}/turns/{turnId}/events", EventsAsync)
            .WithName("personTurnEvents").WithTags(Tag)
            .Produces<string>(StatusCodes.Status200OK, "text/event-stream")
            .Produces<HarnessError>(StatusCodes.Status404NotFound);

        routes.MapDelete("/people/{subject}/turns/{turnId}", CancelAsync)
            .WithName("cancelPersonTurn").WithTags(Tag)
            .Produces(StatusCodes.Status204NoContent)
            .Produces<HarnessError>(StatusCodes.Status404NotFound);

        routes.MapGet("/people/{subject}/conversations/{id}/inbox", Inbox)
            .WithName("conversationInbox").PersonReachable().WithTags(InboxTag)
            .Produces<ConversationInbox>();

        routes.MapPatch("/people/{subject}/conversations/{id}/inbox/{inputId}", ChangeInputAsync)
            .WithName("changeInput").PersonReachable().WithTags(InboxTag)
            .Accepts<InboxDeliveryPatch>("application/json")
            .Produces(StatusCodes.Status204NoContent)
            .Produces<HarnessError>(StatusCodes.Status400BadRequest)
            .Produces<HarnessError>(StatusCodes.Status404NotFound);

        // Cancelling what the inbox no longer holds (delivered, or cancelled already) changes nothing, as in OpenCode.
        routes.MapDelete("/people/{subject}/conversations/{id}/inbox/{inputId}", CancelInput)
            .WithName("cancelInput").PersonReachable().WithTags(InboxTag)
            .Produces(StatusCodes.Status204NoContent);
    }

    private const string InboxTag = "inbox";

    private static IResult Inbox(string subject, string id, HttpContext http, [FromServices] TurnManager turns) =>
        Results.Json(
            new ConversationInbox { Inputs = turns.InboxOf(PluginAuthentication.PluginOf(http), subject, id) },
            AgentContractsJsonContext.Default.ConversationInbox);

    private static async Task<IResult> ChangeInputAsync(
        string subject, string id, string inputId, HttpContext http, [FromServices] TurnManager turns)
    {
        var patch = await HarnessEndpoints.ReadAsync(http, AgentContractsJsonContext.Default.InboxDeliveryPatch);
        if (patch is null || !InputDeliveries.IsKnown(patch.Delivery))
            return HarnessEndpoints.Refusal(
                StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "The delivery is steer or queue.");

        return turns.ChangeInput(PluginAuthentication.PluginOf(http), subject, id, inputId, patch.Delivery)
            ? Results.NoContent()
            : HarnessEndpoints.Refusal(StatusCodes.Status404NotFound, HarnessErrors.InputUnknown);
    }

    private static IResult CancelInput(string subject, string id, string inputId, HttpContext http, [FromServices] TurnManager turns)
    {
        turns.CancelInput(PluginAuthentication.PluginOf(http), subject, id, inputId);
        return Results.NoContent();
    }

    private static IResult List(string subject, HttpContext http, TurnManager turns)
    {
        if (string.IsNullOrWhiteSpace(subject))
            return HarnessEndpoints.Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "The person's subject is required.");

        return Results.Json(
            new RunningTurns
            {
                Turns =
                [
                    .. turns.OpenTurnsOf(PluginAuthentication.PluginOf(http), subject).Select(t => new RunningTurn
                    {
                        TurnId = t.Id,
                        ConversationId = t.Request.ConversationId,
                        Prompt = AnswerText.Of(t.Request.Prompt, t.Request.Answers),
                        StartedBy = t.Request.Person.DisplayName,
                        StartedAt = t.StartedAt,
                        State = t.Running ? TurnStates.Running : TurnStates.Queued,
                        QueuedBehind = t.QueuedBehind,
                    }),
                ],
            },
            AgentContractsJsonContext.Default.RunningTurns);
    }

    private static Task<IResult> ListAsync(string subject, HttpContext http, [FromServices] TurnManager turns) =>
        Task.FromResult(List(subject, http, turns));

    private static async Task<IResult> EventsAsync(
        string subject, string turnId, HttpContext http,
        [FromServices] TurnManager turns, [FromServices] IOptions<HarnessOptions> options)
    {
        if (Own(turns, http, subject, turnId) is not { } turn)
            return HarnessEndpoints.Refusal(StatusCodes.Status404NotFound, HarnessErrors.TurnUnknown);

        var named = http.Request.Query["after"].ToString();
        if (named.Length == 0)
            named = http.Request.Headers["Last-Event-ID"].ToString();
        var after = long.TryParse(named, out var parsed) && parsed > 0 ? parsed : 0;

        await TurnStream.WriteAsync(http, turn, after, options.Value.Heartbeat);
        return Results.Empty;
    }

    private static Task<IResult> CancelAsync(string subject, string turnId, HttpContext http, [FromServices] TurnManager turns)
    {
        if (Own(turns, http, subject, turnId) is not { } turn)
            return Task.FromResult(HarnessEndpoints.Refusal(StatusCodes.Status404NotFound, HarnessErrors.TurnUnknown));

        turn.Cancel();
        return Task.FromResult(Results.NoContent());
    }

    // The plugin's turn, when it is the subject's own.
    private static HarnessTurn? Own(TurnManager turns, HttpContext http, string subject, string turnId) =>
        turns.Find(PluginAuthentication.PluginOf(http), turnId) is { } turn
        && string.Equals(turn.Request.Person.Subject, subject, StringComparison.Ordinal)
            ? turn
            : null;
}
