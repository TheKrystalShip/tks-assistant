using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

using TheKrystalShip.Agent.Commands;

namespace TheKrystalShip.Agent.Service.Commands;

/// <summary>The routes <see cref="CommandEndpoints.MapAssistantCommands"/> mapped, for a host to add its own metadata to.</summary>
/// <param name="List"><c>GET /commands</c>.</param>
/// <param name="Run"><c>POST /commands/{name}</c>, whose action is each command's own.</param>
/// <param name="Tools"><c>GET /tools</c>.</param>
public sealed record AssistantCommandEndpoints(
    RouteHandlerBuilder List,
    RouteHandlerBuilder Run,
    RouteHandlerBuilder Tools);

/// <summary>The command surface: what a caller may type, running one, and the tools behind <c>/tools</c>.</summary>
public static class CommandEndpoints
{
    /// <summary>Maps <c>GET /commands</c>, <c>POST /commands/{name}</c> and <c>GET /tools</c>.</summary>
    public static AssistantCommandEndpoints MapAssistantCommands(this IEndpointRouteBuilder routes)
    {
        // The commands this caller may type, filtered to the actions they hold — a command they cannot run
        // is absent rather than listed and refused, so a surface never offers what it would then reject.
        var list = routes.MapGet("/commands", async (
            HttpContext http, IAssistantCallers callers, AssistantCommands commands, CancellationToken ct) =>
        {
            if (callers.Caller(http) is not { } caller)
                return Results.Unauthorized();

            var held = await callers.HeldAsync(caller, ct);
            return Results.Ok(commands.Catalog.For(held).Select(CommandDto.From).ToArray());
        });

        // Run one command. Unknown names 404 rather than falling through to the model: this route is not
        // a second way to ask a question, and answering one here would hide a client bug.
        var run = routes.MapPost("/commands/{name}", async (
            string name,
            CommandRequest? request,
            HttpContext http,
            IAssistantCallers callers,
            AssistantCommands commands,
            CancellationToken ct) =>
        {
            if (callers.Caller(http) is not { } caller)
                return Results.Unauthorized();

            var origin = http.Request.Headers.TryGetValue(AssistantHeaders.Origin, out var named) && named.Count > 0
                ? named[0]
                : null;

            var command = commands.Catalog.Find(name);
            if (command is null)
                return Results.NotFound(new { error = $"There is no /{name} command." });

            // The same question GET /commands filters on, asked again here rather than trusted from the
            // listing: a client can post any name it likes, and the listing is a convenience, never the
            // authorization.
            var held = await callers.HeldAsync(caller, ct);
            if (!held(command.Action))
                return Results.Json(
                    new { error = $"/{command.Name} needs {command.Action}." },
                    statusCode: StatusCodes.Status403Forbidden);

            if (!ChatCommandCatalog.TryReadState(request?.Argument, out var requested))
                return Results.BadRequest(new
                {
                    error = $"/{command.Name} takes {ChatCommandCatalog.On} or {ChatCommandCatalog.Off}, "
                          + "or nothing at all to toggle it.",
                });

            // Resolved exactly as a turn resolves it, so a command acts on the conversation the next thing
            // said will continue.
            var conversation = callers.Conversation(http, caller, request?.ConversationId);

            // A listed command with no body is a fault in the host's composition — reported as one rather
            // than as a 404, which would say the command does not exist when the catalog says it does.
            if (commands.HandlerFor(command) is not { } handler)
                return Results.Problem(
                    $"/{command.Name} is listed but not implemented.",
                    statusCode: StatusCodes.Status501NotImplemented);

            return await handler(
                new CommandInvocation(command, caller, held, conversation, requested, origin, http), ct);
        });

        // The tools the caller would be offered, with names, descriptions and parameters — fully
        // server-derived, no client input. Lets a surface list them, and backs /tools.
        var tools = routes.MapGet("/tools", async (
            HttpContext http, IAssistantCallers callers, IAssistantToolOffer offer, CancellationToken ct) =>
            callers.Caller(http) is not { } caller
                ? Results.Unauthorized()
                : Results.Ok(await offer.OfferedAsync(caller, ct)));

        return new AssistantCommandEndpoints(list, run, tools);
    }
}
