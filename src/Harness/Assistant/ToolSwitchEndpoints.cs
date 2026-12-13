using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Auth;
using TheKrystalShip.Harness.Memory;
using TheKrystalShip.Harness.Profiles;

namespace TheKrystalShip.Harness.Assistant;

/// <summary>
/// The operators' switches of the agent's tools (<see cref="ToolSwitchBook"/>). Both routes are the operators': the front
/// gates them and marks the caller with <see cref="HarnessRoutes.OperatorHeader"/>, and the harness refuses a request that
/// lacks the mark. The agent is the request's.
/// </summary>
internal static class ToolSwitchEndpoints
{
    public static void MapToolSwitches(this IEndpointRouteBuilder routes)
    {
        const string Tag = "agents";
        var switches = routes.MapGroup(HarnessRoutes.ToolSwitches).AddEndpointFilter(OperatorsOnlyAsync);

        switches.MapGet("", ListAsync)
            .WithName("listToolSwitches").WithTags(Tag)
            .Produces<ToolSwitchList>()
            .Produces<HarnessError>(StatusCodes.Status403Forbidden)
            .Produces<HarnessError>(StatusCodes.Status503ServiceUnavailable);

        switches.MapPut("/{tool}", SetAsync)
            .WithName("switchTool").WithTags(Tag)
            .Accepts<ToolSwitchSet>("application/json")
            .Produces<ToolSwitchList>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest)
            .Produces<HarnessError>(StatusCodes.Status403Forbidden)
            .Produces<HarnessError>(StatusCodes.Status404NotFound)
            .Produces<HarnessError>(StatusCodes.Status503ServiceUnavailable);
    }

    private static async ValueTask<object?> OperatorsOnlyAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next) =>
        KnowledgeEndpoints.OperatorOf(context.HttpContext) is null
            ? HarnessEndpoints.Refusal(StatusCodes.Status403Forbidden, HarnessErrors.Forbidden, "Only the host's operators switch the assistant's tools.")
            : await next(context);

    private static IResult Unread() =>
        HarnessEndpoints.Refusal(StatusCodes.Status503ServiceUnavailable, HarnessErrors.AgentUnavailable, "The agent's definition has not been read.");

    private static async Task<IResult> ListAsync(HttpContext http, [FromServices] ToolSwitchBook book) =>
        await book.ListAsync(FrontAuthentication.AgentOf(http), http.RequestAborted) is { } list
            ? Results.Json(list, AgentContractsJsonContext.Default.ToolSwitchList)
            : Unread();

    private static async Task<IResult> SetAsync(
        string tool, HttpContext http, [FromServices] ToolSwitchBook book, [FromServices] ILogger<ToolSwitchBook> logger)
    {
        var body = await HarnessEndpoints.ReadAsync(http, AgentContractsJsonContext.Default.ToolSwitchSet);
        if (body is null)
            return HarnessEndpoints.Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "The body needs on: true or false.");

        var agent = FrontAuthentication.AgentOf(http);
        var by = KnowledgeEndpoints.OperatorOf(http)!;
        switch (await book.SetAsync(agent, tool, body.On, by, http.RequestAborted))
        {
            case ToolSwitchOutcome.NoProfile:
                return Unread();
            case ToolSwitchOutcome.UnknownTool:
                return HarnessEndpoints.Refusal(StatusCodes.Status404NotFound, HarnessErrors.NotFound, $"The assistant has no tool called {tool}.");
            case ToolSwitchOutcome.Fixed:
                return HarnessEndpoints.Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, $"{tool} is never switched off.");
        }

        // A switch reaches every person's conversations with the agent, so who switched what is in the journal.
        logger.LogInformation("{Subject} switched {Tool} of {Agent} {State}", by, tool, agent, body.On ? "on" : "off");
        return await ListAsync(http, book);
    }
}
