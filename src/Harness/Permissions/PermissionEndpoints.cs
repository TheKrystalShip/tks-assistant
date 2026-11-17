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
    /// <summary>The longest feedback a rejection carries.</summary>
    internal const int MaxMessage = 4000;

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
        string turnId, string callId, HttpContext http, [FromServices] TurnManager turns)
    {
        if (turns.Find(PluginAuthentication.PluginOf(http), turnId) is not { } turn)
            return HarnessEndpoints.Refusal(StatusCodes.Status404NotFound, HarnessErrors.TurnUnknown);

        var post = await HarnessEndpoints.ReadAsync(http, AgentContractsJsonContext.Default.PermissionAskPost);
        if (post is null)
            return HarnessEndpoints.Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "The body is not an ask.");

        var problems = new List<string>();
        if (post.Patterns.Count > 50 || post.Patterns.Any(p => string.IsNullOrEmpty(p) || p.Length > 500))
            problems.Add("patterns: at most 50, each 1 to 500 characters");
        if (post.Always is { } always && (always.Count > 50 || always.Any(p => string.IsNullOrEmpty(p) || p.Length > 500)))
            problems.Add("always: at most 50, each 1 to 500 characters");
        if (post.Title.Length > 200)
            problems.Add("title is at most 200 characters");
        if (post.Summary is { Length: > 2000 })
            problems.Add("summary is at most 2000 characters");
        foreach (var edit in post.Edits ?? [])
        {
            if (string.IsNullOrWhiteSpace(edit.Path) || edit.Path.Length > 512)
                problems.Add("edits[].path is required and at most 512 characters");
            if ((edit.Before?.Length ?? 0) > ChangeEdit.MaxText || (edit.After?.Length ?? 0) > ChangeEdit.MaxText)
                problems.Add($"edits[].before and .after are at most {ChangeEdit.MaxText} characters");
        }

        if (problems.Count > 0)
            return HarnessEndpoints.Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, problems: problems);

        var (outcome, decision) = await turns.AskAsync(turn, callId, post, http.RequestAborted);
        return outcome switch
        {
            CallOutcome.Accepted => Results.Json(decision!, AgentContractsJsonContext.Default.PermissionDecision),
            CallOutcome.Closed => HarnessEndpoints.Refusal(StatusCodes.Status409Conflict, HarnessErrors.CallClosed),
            _ => HarnessEndpoints.Refusal(StatusCodes.Status404NotFound, HarnessErrors.CallUnknown),
        };
    }

    private static async Task<IResult> ReplyAsync(
        string subject, string turnId, string requestId, HttpContext http, [FromServices] TurnManager turns)
    {
        var post = await HarnessEndpoints.ReadAsync(http, AgentContractsJsonContext.Default.PermissionReplyPost);
        if (post is null || !PermissionReplies.All.Contains(post.Reply))
            return HarnessEndpoints.Refusal(
                StatusCodes.Status400BadRequest, HarnessErrors.BadRequest,
                $"reply is one of {string.Join(", ", PermissionReplies.All)}.");
        if (post.Message is { Length: > MaxMessage })
            return HarnessEndpoints.Refusal(
                StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, $"message is at most {MaxMessage} characters.");

        var outcome = await turns.ReplyAsync(
            PluginAuthentication.PluginOf(http), subject, turnId, requestId, post, http.RequestAborted);
        return outcome switch
        {
            ReplyOutcome.Accepted => Results.NoContent(),
            ReplyOutcome.Replied => HarnessEndpoints.Refusal(StatusCodes.Status409Conflict, HarnessErrors.PermissionReplied),
            _ => HarnessEndpoints.Refusal(StatusCodes.Status404NotFound, HarnessErrors.PermissionUnknown),
        };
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
