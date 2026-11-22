using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Auth;
using TheKrystalShip.Harness.Turns;
using TheKrystalShip.Llm.Interfaces;

namespace TheKrystalShip.Harness.Permissions;

/// <summary>
/// Permission's routes (decisions 0110 and 0114): a running call's ask, the person's answer to one, and the
/// rules and saved approvals a person's turns run under.
/// </summary>
internal static class PermissionEndpoints
{
    public static void MapPermissions(this IEndpointRouteBuilder routes)
    {
        const string Tag = "permissions";

        routes.MapPost("/turns/{turnId}/tools/{callId}/permission", AskAsync)
            .WithName("askPermission").WithTags(Tag)
            .Accepts<PermissionAskPost>("application/json")
            .Produces<PermissionDecision>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest)
            .Produces<HarnessError>(StatusCodes.Status404NotFound)
            .Produces<HarnessError>(StatusCodes.Status409Conflict);

        routes.MapPost("/people/{subject}/turns/{turnId}/permissions/{requestId}", ReplyAsync)
            .WithName("replyPermission").WithTags(Tag)
            .Accepts<PermissionReplyPost>("application/json")
            .Produces(StatusCodes.Status204NoContent)
            .Produces<HarnessError>(StatusCodes.Status400BadRequest)
            .Produces<HarnessError>(StatusCodes.Status404NotFound)
            .Produces<HarnessError>(StatusCodes.Status409Conflict);

        routes.MapGet("/people/{subject}/permissions", ListAsync)
            .WithName("permissions").WithTags(Tag).PersonReachable()
            .Produces<PermissionList>();

        routes.MapDelete("/people/{subject}/permissions/{id}", RemoveAsync)
            .WithName("removeApproval").WithTags(Tag).PersonReachable()
            .Produces(StatusCodes.Status204NoContent)
            .Produces<HarnessError>(StatusCodes.Status404NotFound);
    }

    private static async Task<IResult> AskAsync(
        string turnId, string callId, HttpContext http, [FromServices] LocalHarness harness)
    {
        var post = await HarnessEndpoints.ReadAsync(http, AgentContractsJsonContext.Default.PermissionAskPost);
        if (post is null)
            return harness.Find(PluginAuthentication.PluginOf(http), turnId) is null
                ? HarnessEndpoints.Refusal(StatusCodes.Status404NotFound, HarnessErrors.TurnUnknown)
                : HarnessEndpoints.Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "The body is not an ask.");

        var asked = await harness.AskAsync(PluginAuthentication.PluginOf(http), turnId, callId, post, http.RequestAborted);
        return asked.Refusal is { } refusal
            ? HarnessEndpoints.Refusal(refusal)
            : Results.Json(asked.Value!, AgentContractsJsonContext.Default.PermissionDecision);
    }

    private static async Task<IResult> ReplyAsync(
        string subject, string turnId, string requestId, HttpContext http, [FromServices] LocalHarness harness)
    {
        var post = await HarnessEndpoints.ReadAsync(http, AgentContractsJsonContext.Default.PermissionReplyPost);
        if (post is null)
            return HarnessEndpoints.Refusal(
                StatusCodes.Status400BadRequest, HarnessErrors.BadRequest,
                $"reply is one of {string.Join(", ", PermissionReplies.All)}.");

        return HarnessEndpoints.NoContentOr(
            await harness.ReplyAsync(PluginAuthentication.PluginOf(http), subject, turnId, requestId, post, http.RequestAborted));
    }

    private static async Task<IResult> ListAsync(
        string subject, HttpContext http, [FromServices] IApprovalStore approvals, [FromServices] Profiles.ProfileRegistry profiles)
    {
        var plugin = PluginAuthentication.PluginOf(http);
        var saved = await approvals.ListAsync(plugin, subject, http.RequestAborted);
        return Results.Json(
            new PermissionList
            {
                Rules = profiles.Current(plugin)?.Profile.Permissions ?? [],
                Approvals =
                [
                    .. saved.Select(a => new SavedApproval
                    {
                        Id = a.Id, Permission = a.Permission, Pattern = a.Pattern, Title = a.Title, CreatedAt = a.CreatedAt,
                    }),
                ],
            },
            AgentContractsJsonContext.Default.PermissionList);
    }

    private static async Task<IResult> RemoveAsync(
        string subject, string id, HttpContext http, [FromServices] IApprovalStore approvals) =>
        await approvals.RemoveAsync(PluginAuthentication.PluginOf(http), subject, id, http.RequestAborted)
            ? Results.NoContent()
            : HarnessEndpoints.Refusal(StatusCodes.Status404NotFound, HarnessErrors.NotFound);
}
