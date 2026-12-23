using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Assistant;
using TheKrystalShip.Harness.Callers;
using TheKrystalShip.Harness.Memory;

namespace TheKrystalShip.Harness.Hooks;

/// <summary>
/// The agent's hooks (<see cref="HookBook"/>), for the host's operators: the front gates the routes and marks the caller with
/// <see cref="HarnessRoutes.OperatorHeader"/>, and the harness refuses a request that lacks the mark. Every change is answered
/// with the list as it stands after.
/// </summary>
internal static class HookEndpoints
{
    public static void MapHooks(this IEndpointRouteBuilder routes)
    {
        const string Tag = "agents";
        var hooks = routes.MapGroup(HarnessRoutes.Hooks).AddEndpointFilter(OperatorsOnlyAsync);

        hooks.MapGet("", List).WithName("listHooks").WithTags(Tag)
            .Produces<HookList>()
            .Produces<HarnessError>(StatusCodes.Status403Forbidden)
            .Produces<HarnessError>(StatusCodes.Status503ServiceUnavailable);
        hooks.MapPost("", (HttpContext http, [FromServices] HookBook book, [FromServices] ILogger<HookBook> logger) => WriteAsync(null, http, book, logger))
            .WithName("writeHook").WithTags(Tag).Accepts<HookWrite>("application/json").Changes();
        hooks.MapPost("/try", TryAsync).WithName("tryHook").WithTags(Tag).Accepts<HookTry>("application/json")
            .Produces<HookTried>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest)
            .Produces<HarnessError>(StatusCodes.Status403Forbidden)
            .Produces<HarnessError>(StatusCodes.Status503ServiceUnavailable);
        hooks.MapPut("/{name}", SetAsync).WithName("switchHook").WithTags(Tag).Accepts<HookSet>("application/json").Changes();
        hooks.MapPut("/{name}/text", (string name, HttpContext http, [FromServices] HookBook book, [FromServices] ILogger<HookBook> logger) => WriteAsync(name, http, book, logger))
            .WithName("rewriteHook").WithTags(Tag).Accepts<HookWrite>("application/json").Changes();
        hooks.MapDelete("/{name}", Remove).WithName("removeHook").WithTags(Tag).Changes();
    }

    private static void Changes(this RouteHandlerBuilder route) => route
        .Produces<HookList>()
        .Produces<HarnessError>(StatusCodes.Status400BadRequest)
        .Produces<HarnessError>(StatusCodes.Status403Forbidden)
        .Produces<HarnessError>(StatusCodes.Status404NotFound)
        .Produces<HarnessError>(StatusCodes.Status503ServiceUnavailable);

    private static async ValueTask<object?> OperatorsOnlyAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next) =>
        KnowledgeEndpoints.OperatorOf(context.HttpContext) is null
            ? HarnessEndpoints.Refusal(StatusCodes.Status403Forbidden, HarnessErrors.Forbidden, "Only the host's operators manage the assistant's hooks.")
            : await next(context);

    private static IResult List(HttpContext http, [FromServices] HookBook book) =>
        book.List(AgentScope.AgentOf(http)) is { } list
            ? Results.Json(list, AgentContractsJsonContext.Default.HookList)
            : HarnessEndpoints.Refusal(StatusCodes.Status503ServiceUnavailable, HarnessErrors.AgentUnavailable, "The agent's definition has not been read.");

    private static async Task<IResult> SetAsync(string name, HttpContext http, [FromServices] HookBook book, [FromServices] ILogger<HookBook> logger) =>
        await HarnessEndpoints.ReadAsync(http, AgentContractsJsonContext.Default.HookSet) is { } body
            ? Answer(http, book, logger, name, body.On ? "switched on" : "switched off", (agent, by) => book.Set(agent, name, body.On, by))
            : HarnessEndpoints.Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "The body needs on: true or false.");

    private static async Task<IResult> WriteAsync(string? name, HttpContext http, HookBook book, ILogger<HookBook> logger) =>
        await HarnessEndpoints.ReadAsync(http, AgentContractsJsonContext.Default.HookWrite) is { } body
            ? Answer(http, book, logger, name ?? body.Title, "wrote", (agent, by) => book.Write(agent, name, body, by))
            : HarnessEndpoints.Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "The body needs title, point, script, and the tool where it is for one.");

    // A script runs here as it would in a turn, so who tried one is in the journal as well.
    private static async Task<IResult> TryAsync(HttpContext http, [FromServices] HookBook book, [FromServices] ILogger<HookBook> logger)
    {
        var agent = AgentScope.AgentOf(http);
        if (book.List(agent) is null)
            return List(http, book);
        if (await HarnessEndpoints.ReadAsync(http, AgentContractsJsonContext.Default.HookTry) is not { } body)
            return HarnessEndpoints.Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "The body needs the hook, and a call or a text to try it on.");
        logger.LogInformation("{Subject} tried a hook of {Agent}", KnowledgeEndpoints.OperatorOf(http), agent);
        var (tried, refused) = await book.TryAsync(agent, body, http.RequestAborted);
        return tried is null
            ? HarnessEndpoints.Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, refused!.Refusal)
            : Results.Json(tried, AgentContractsJsonContext.Default.HookTried);
    }

    private static IResult Remove(string name, HttpContext http, [FromServices] HookBook book, [FromServices] ILogger<HookBook> logger) =>
        Answer(http, book, logger, name, "removed", (agent, _) => book.Remove(agent, name));

    private static IResult Answer(
        HttpContext http, HookBook book, ILogger<HookBook> logger, string hook, string did, Func<string, string, HookRefusal?> change)
    {
        var agent = AgentScope.AgentOf(http);
        var by = KnowledgeEndpoints.OperatorOf(http)!;
        if (book.List(agent) is null)
            return List(http, book);
        if (change(agent, by) is { } refused)
            return refused.Unknown
                ? HarnessEndpoints.Refusal(StatusCodes.Status404NotFound, HarnessErrors.NotFound, refused.Refusal)
                : HarnessEndpoints.Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, refused.Refusal);

        // A hook reaches every person's conversations with the agent, so who changed what is in the journal.
        logger.LogInformation("{Subject} {Did} the hook {Hook} of {Agent}", by, did, hook, agent);
        return List(http, book);
    }
}
