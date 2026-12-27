using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Callers;

namespace TheKrystalShip.Harness.Conversations;

/// <summary>The commands every assistant answers to, listed and run (<see cref="LocalHarness.RunCommandAsync"/>).</summary>
internal static class CommandEndpoints
{
    public static void MapCommands(this IEndpointRouteBuilder routes)
    {
        const string Tag = "commands";

        routes.MapGet(HarnessRoutes.Commands, () =>
                Results.Json(new CommandList { Commands = LocalHarness.Commands }, AgentContractsJsonContext.Default.CommandList))
            .WithName("listCommands").WithTags(Tag)
            .Produces<CommandList>();

        routes.MapPost("/commands/{name}", RunAsync)
            .WithName("runCommand").WithTags(Tag)
            .Accepts<CommandRequest>("application/json")
            .Produces<CommandResult>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest)
            .Produces<HarnessError>(StatusCodes.Status404NotFound)
            .Produces<HarnessError>(StatusCodes.Status409Conflict)
            .Produces<HarnessError>(StatusCodes.Status503ServiceUnavailable);
    }

    private static async Task<IResult> RunAsync(string name, HttpContext http, [FromServices] LocalHarness harness)
    {
        var request = await HarnessEndpoints.ReadAsync(http, AgentContractsJsonContext.Default.CommandRequest);
        var ran = await harness.RunCommandAsync(AgentScope.AgentOf(http), name, request ?? new CommandRequest(), http.RequestAborted);
        return ran.Refusal is { } refusal
            ? HarnessEndpoints.Refusal(refusal)
            : Results.Json(ran.Value!, AgentContractsJsonContext.Default.CommandResult);
    }
}
