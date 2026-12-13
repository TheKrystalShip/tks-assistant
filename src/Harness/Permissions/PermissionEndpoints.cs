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
/// Permission's routes (decisions 0110, 0114 and 0142): the person's answer to an ask, and the rules and saved
/// approvals a person's turns run under.
/// </summary>
internal static class PermissionEndpoints
{
    public static void MapPermissions(this IEndpointRouteBuilder routes)
    {
        const string Tag = "permissions";

        routes.MapPost("/people/{subject}/turns/{turnId}/permissions/{requestId}", ReplyAsync)
            .WithName("replyPermission").WithTags(Tag)
            .Accepts<PermissionReplyPost>("application/json")
            .Produces(StatusCodes.Status204NoContent)
            .Produces<HarnessError>(StatusCodes.Status400BadRequest)
            .Produces<HarnessError>(StatusCodes.Status404NotFound)
            .Produces<HarnessError>(StatusCodes.Status409Conflict);

        routes.MapGet("/people/{subject}/permissions", ListAsync)
            .WithName("permissions").WithTags(Tag)
            .Produces<PermissionList>();

        routes.MapGet("/people/{subject}/conversations/{conversationId}/rules", ConversationRulesAsync)
            .WithName("conversationRules").WithTags(Tag)
            .Produces<ConversationRuleList>();

        routes.MapPost("/people/{subject}/conversations/{conversationId}/rules", SetConversationRuleAsync)
            .WithName("setConversationRule").WithTags(Tag)
            .Accepts<ConversationRulePost>("application/json")
            .Produces<ConversationRuleList>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest);

        routes.MapGet("/people/{subject}/schedules", SchedulesAsync)
            .WithName("schedules").WithTags("schedules")
            .Produces<ScheduleList>();

        routes.MapGet("/people/{subject}/conversations/{conversationId}/schedules", ConversationSchedulesAsync)
            .WithName("conversationSchedules").WithTags("schedules")
            .Produces<ScheduleList>();

        routes.MapDelete("/people/{subject}/conversations/{conversationId}/schedules/{scheduleId}", RemoveScheduleAsync)
            .WithName("removeSchedule").WithTags("schedules")
            .Produces(StatusCodes.Status204NoContent)
            .Produces<HarnessError>(StatusCodes.Status404NotFound);

        routes.MapGet("/people/{subject}/monitors", MonitorsAsync)
            .WithName("monitors").WithTags("monitors")
            .Produces<MonitorList>();

        routes.MapGet("/people/{subject}/conversations/{conversationId}/monitors", ConversationMonitorsAsync)
            .WithName("conversationMonitors").WithTags("monitors")
            .Produces<MonitorList>();

        routes.MapDelete("/people/{subject}/monitors/{monitorId}", StopMonitorAsync)
            .WithName("stopMonitor").WithTags("monitors")
            .Produces(StatusCodes.Status204NoContent)
            .Produces<HarnessError>(StatusCodes.Status404NotFound);

        routes.MapGet("/people/{subject}/event-subscriptions", EventsAsync)
            .WithName("eventSubscriptions").WithTags("events")
            .Produces<EventSubscriptionList>();

        routes.MapGet("/people/{subject}/conversations/{conversationId}/event-subscriptions", ConversationEventsAsync)
            .WithName("conversationEventSubscriptions").WithTags("events")
            .Produces<EventSubscriptionList>();

        routes.MapDelete("/people/{subject}/event-subscriptions/{subscriptionId}", RemoveEventAsync)
            .WithName("removeEventSubscription").WithTags("events")
            .Produces(StatusCodes.Status204NoContent)
            .Produces<HarnessError>(StatusCodes.Status404NotFound);

        routes.MapDelete("/people/{subject}/permissions/{id}", RemoveAsync)
            .WithName("removeApproval").WithTags(Tag)
            .Produces(StatusCodes.Status204NoContent)
            .Produces<HarnessError>(StatusCodes.Status404NotFound);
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
            await harness.ReplyAsync(FrontAuthentication.AgentOf(http), subject, turnId, requestId, post, http.RequestAborted));
    }

    private static async Task<IResult> ListAsync(string subject, HttpContext http, [FromServices] LocalHarness harness) =>
        Results.Json(
            await harness.ListApprovalsAsync(FrontAuthentication.AgentOf(http), subject, http.RequestAborted),
            AgentContractsJsonContext.Default.PermissionList);

    private static async Task<IResult> ConversationRulesAsync(
        string subject, string conversationId, HttpContext http, [FromServices] LocalHarness harness) =>
        Results.Json(
            await harness.ListConversationRulesAsync(FrontAuthentication.AgentOf(http), subject, conversationId, http.RequestAborted),
            AgentContractsJsonContext.Default.ConversationRuleList);

    private static async Task<IResult> SetConversationRuleAsync(
        string subject, string conversationId, HttpContext http, [FromServices] LocalHarness harness)
    {
        var post = await HarnessEndpoints.ReadAsync(http, AgentContractsJsonContext.Default.ConversationRulePost);
        if (post is null || string.IsNullOrWhiteSpace(post.Permission))
            return HarnessEndpoints.Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "The body names no permission.");

        var set = await harness.SetConversationRuleAsync(FrontAuthentication.AgentOf(http), subject, conversationId, post, http.RequestAborted);
        return set.Refusal is { } refusal
            ? HarnessEndpoints.Refusal(refusal)
            : Results.Json(set.Value!, AgentContractsJsonContext.Default.ConversationRuleList);
    }

    private static async Task<IResult> SchedulesAsync(string subject, HttpContext http, [FromServices] LocalHarness harness) =>
        Results.Json(
            await harness.SchedulesAsync(FrontAuthentication.AgentOf(http), subject, http.RequestAborted),
            AgentContractsJsonContext.Default.ScheduleList);

    private static async Task<IResult> ConversationSchedulesAsync(
        string subject, string conversationId, HttpContext http, [FromServices] LocalHarness harness) =>
        Results.Json(
            await harness.ConversationSchedulesAsync(FrontAuthentication.AgentOf(http), subject, conversationId, http.RequestAborted),
            AgentContractsJsonContext.Default.ScheduleList);

    private static async Task<IResult> RemoveScheduleAsync(
        string subject, string conversationId, string scheduleId, HttpContext http, [FromServices] LocalHarness harness) =>
        HarnessEndpoints.NoContentOr(await harness.RemoveScheduleAsync(
            FrontAuthentication.AgentOf(http), subject, conversationId, scheduleId, http.RequestAborted));

    private static async Task<IResult> MonitorsAsync(string subject, HttpContext http, [FromServices] LocalHarness harness) =>
        Results.Json(
            await harness.MonitorsAsync(FrontAuthentication.AgentOf(http), subject, http.RequestAborted),
            AgentContractsJsonContext.Default.MonitorList);

    private static async Task<IResult> ConversationMonitorsAsync(
        string subject, string conversationId, HttpContext http, [FromServices] LocalHarness harness) =>
        Results.Json(
            await harness.ConversationMonitorsAsync(FrontAuthentication.AgentOf(http), subject, conversationId, http.RequestAborted),
            AgentContractsJsonContext.Default.MonitorList);

    private static async Task<IResult> StopMonitorAsync(
        string subject, string monitorId, HttpContext http, [FromServices] LocalHarness harness) =>
        HarnessEndpoints.NoContentOr(await harness.StopMonitorAsync(FrontAuthentication.AgentOf(http), subject, monitorId, http.RequestAborted));

    private static async Task<IResult> EventsAsync(string subject, HttpContext http, [FromServices] LocalHarness harness) =>
        Results.Json(
            await harness.EventsAsync(FrontAuthentication.AgentOf(http), subject, http.RequestAborted),
            AgentContractsJsonContext.Default.EventSubscriptionList);

    private static async Task<IResult> ConversationEventsAsync(
        string subject, string conversationId, HttpContext http, [FromServices] LocalHarness harness) =>
        Results.Json(
            await harness.ConversationEventsAsync(FrontAuthentication.AgentOf(http), subject, conversationId, http.RequestAborted),
            AgentContractsJsonContext.Default.EventSubscriptionList);

    private static async Task<IResult> RemoveEventAsync(
        string subject, string subscriptionId, HttpContext http, [FromServices] LocalHarness harness) =>
        HarnessEndpoints.NoContentOr(await harness.RemoveEventAsync(
            FrontAuthentication.AgentOf(http), subject, subscriptionId, http.RequestAborted));

    private static async Task<IResult> RemoveAsync(string subject, string id, HttpContext http, [FromServices] LocalHarness harness) =>
        HarnessEndpoints.NoContentOr(await harness.RemoveApprovalAsync(FrontAuthentication.AgentOf(http), subject, id, http.RequestAborted));
}
