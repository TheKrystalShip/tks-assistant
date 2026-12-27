using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Callers;
using TheKrystalShip.Harness.Turns;

namespace TheKrystalShip.Harness.Conversations;

/// <summary>What waits in a person's conversation: listed, changed between steer and queue, or cancelled.</summary>
internal static class InboxEndpoints
{
    public static void MapInbox(this IEndpointRouteBuilder routes)
    {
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
}
