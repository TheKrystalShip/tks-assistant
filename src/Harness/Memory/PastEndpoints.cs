using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Callers;

namespace TheKrystalShip.Harness.Memory;

/// <summary>The switch of the search of a person's past conversations with an agent, and how far that search has read them.</summary>
internal static class PastEndpoints
{
    public static void MapPastConversations(this IEndpointRouteBuilder routes)
    {
        const string Tag = "memory";

        routes.MapGet("/people/{subject}/past-conversations", Get)
            .WithName("pastConversations").WithTags(Tag)
            .Produces<PastConversations>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest);

        routes.MapPut("/people/{subject}/past-conversations", PutAsync)
            .WithName("switchPastConversations").WithTags(Tag)
            .Accepts<PastConversationsWrite>("application/json")
            .Produces<PastConversations>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest)
            .Produces<HarnessError>(StatusCodes.Status409Conflict);
    }

    private static IResult Get(string subject, HttpContext http, [FromServices] LocalHarness harness) =>
        Answer(harness.PastConversations(AgentScope.AgentOf(http), subject));

    private static async Task<IResult> PutAsync(string subject, HttpContext http, [FromServices] LocalHarness harness)
    {
        var write = await HarnessEndpoints.ReadAsync(http, AgentContractsJsonContext.Default.PastConversationsWrite);
        return Answer(harness.SetPastConversations(AgentScope.AgentOf(http), subject, write?.On));
    }

    private static IResult Answer(Answer<PastConversations> answered) =>
        answered.Refusal is { } refusal
            ? HarnessEndpoints.Refusal(refusal)
            : Results.Json(answered.Value!, AgentContractsJsonContext.Default.PastConversations);
}
