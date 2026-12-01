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

        routes.MapGet("/people/{subject}/conversations/{conversationId}/rules", ConversationRulesAsync)
            .WithName("conversationRules").WithTags(Tag).PersonReachable()
            .Produces<ConversationRuleList>();

        routes.MapPost("/people/{subject}/conversations/{conversationId}/rules", SetConversationRuleAsync)
            .WithName("setConversationRule").WithTags(Tag).PersonReachable()
            .Accepts<ConversationRulePost>("application/json")
            .Produces<ConversationRuleList>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest);

        routes.MapGet("/people/{subject}/schedules", SchedulesAsync)
            .WithName("schedules").WithTags("schedules").PersonReachable()
            .Produces<ScheduleList>();

        routes.MapGet("/people/{subject}/conversations/{conversationId}/schedules", ConversationSchedulesAsync)
            .WithName("conversationSchedules").WithTags("schedules").PersonReachable()
            .Produces<ScheduleList>();

        routes.MapDelete("/people/{subject}/conversations/{conversationId}/schedules/{scheduleId}", RemoveScheduleAsync)
            .WithName("removeSchedule").WithTags("schedules").PersonReachable()
            .Produces(StatusCodes.Status204NoContent)
            .Produces<HarnessError>(StatusCodes.Status404NotFound);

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

    private static async Task<IResult> ListAsync(string subject, HttpContext http, [FromServices] LocalHarness harness) =>
        Results.Json(
            await harness.ListApprovalsAsync(PluginAuthentication.PluginOf(http), subject, http.RequestAborted),
            AgentContractsJsonContext.Default.PermissionList);

    private static async Task<IResult> ConversationRulesAsync(
        string subject, string conversationId, HttpContext http, [FromServices] LocalHarness harness) =>
        Results.Json(
            await harness.ListConversationRulesAsync(PluginAuthentication.PluginOf(http), subject, conversationId, http.RequestAborted),
            AgentContractsJsonContext.Default.ConversationRuleList);

    private static async Task<IResult> SetConversationRuleAsync(
        string subject, string conversationId, HttpContext http, [FromServices] LocalHarness harness)
    {
        var post = await HarnessEndpoints.ReadAsync(http, AgentContractsJsonContext.Default.ConversationRulePost);
        if (post is null || string.IsNullOrWhiteSpace(post.Permission))
            return HarnessEndpoints.Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "The body names no permission.");

        var set = await harness.SetConversationRuleAsync(PluginAuthentication.PluginOf(http), subject, conversationId, post, http.RequestAborted);
        return set.Refusal is { } refusal
            ? HarnessEndpoints.Refusal(refusal)
            : Results.Json(set.Value!, AgentContractsJsonContext.Default.ConversationRuleList);
    }

    private static async Task<IResult> SchedulesAsync(string subject, HttpContext http, [FromServices] LocalHarness harness) =>
        Results.Json(
            await harness.SchedulesAsync(PluginAuthentication.PluginOf(http), subject, http.RequestAborted),
            AgentContractsJsonContext.Default.ScheduleList);

    private static async Task<IResult> ConversationSchedulesAsync(
        string subject, string conversationId, HttpContext http, [FromServices] LocalHarness harness) =>
        Results.Json(
            await harness.ConversationSchedulesAsync(PluginAuthentication.PluginOf(http), subject, conversationId, http.RequestAborted),
            AgentContractsJsonContext.Default.ScheduleList);

    private static async Task<IResult> RemoveScheduleAsync(
        string subject, string conversationId, string scheduleId, HttpContext http, [FromServices] LocalHarness harness) =>
        HarnessEndpoints.NoContentOr(await harness.RemoveScheduleAsync(
            PluginAuthentication.PluginOf(http), subject, conversationId, scheduleId, http.RequestAborted));

    private static async Task<IResult> RemoveAsync(string subject, string id, HttpContext http, [FromServices] LocalHarness harness) =>
        HarnessEndpoints.NoContentOr(await harness.RemoveApprovalAsync(PluginAuthentication.PluginOf(http), subject, id, http.RequestAborted));
}
