using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Auth;

namespace TheKrystalShip.Harness.Sync;

/// <summary>
/// What a harness holds of a person's stores, read after a cursor, and the entries it lacks written to it, so a second
/// harness of the same person (a phone's) holds the same conversations, memory, profile and approvals.
/// </summary>
/// <remarks>
/// The person is the subject in the route and the store is the last segment (<see cref="SyncStores"/>). A read names
/// the cursor it follows (<c>after</c>, a row id of the answering harness) and a page size (<c>limit</c>); an entry
/// never changes once written, so a write of entries already held changes nothing.
/// </remarks>
internal static class SyncEndpoints
{
    /// <summary>The most a write of entries may carry, bytes of attachments included.</summary>
    private const long MaxPushBytes = 64L * 1024 * 1024;

    public static void MapSync(this IEndpointRouteBuilder routes)
    {
        const string Tag = "sync";

        routes.MapGet("/people/{subject}/sync/conversations", PullConversationsAsync)
            .WithName("pullConversations").PersonReachable(capability: HarnessCapabilities.Sync).WithTags(Tag)
            .Produces<ConversationSyncPage>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest);
        routes.MapPost("/people/{subject}/sync/conversations", PushConversationsAsync)
            .WithName("pushConversations").PersonReachable(capability: HarnessCapabilities.Sync).WithTags(Tag)
            .Accepts<ConversationSyncPush>("application/json")
            .Produces<SyncWriteResult>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest);

        routes.MapGet("/people/{subject}/sync/memory", PullMemoryAsync)
            .WithName("pullMemory").PersonReachable(capability: HarnessCapabilities.Sync).WithTags(Tag)
            .Produces<KeyedSyncPage>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest);
        routes.MapPost("/people/{subject}/sync/memory", PushMemoryAsync)
            .WithName("pushMemory").PersonReachable(capability: HarnessCapabilities.Sync).WithTags(Tag)
            .Accepts<KeyedSyncPush>("application/json")
            .Produces<SyncWriteResult>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest);

        routes.MapGet("/people/{subject}/sync/profile", PullProfileAsync)
            .WithName("pullProfile").PersonReachable(capability: HarnessCapabilities.Sync).WithTags(Tag)
            .Produces<KeyedSyncPage>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest);
        routes.MapPost("/people/{subject}/sync/profile", PushProfileAsync)
            .WithName("pushProfile").PersonReachable(capability: HarnessCapabilities.Sync).WithTags(Tag)
            .Accepts<KeyedSyncPush>("application/json")
            .Produces<SyncWriteResult>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest);

        routes.MapGet("/people/{subject}/sync/approvals", PullApprovalsAsync)
            .WithName("pullApprovals").PersonReachable(capability: HarnessCapabilities.Sync).WithTags(Tag)
            .Produces<ApprovalSyncPage>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest);
        routes.MapPost("/people/{subject}/sync/approvals", PushApprovalsAsync)
            .WithName("pushApprovals").PersonReachable(capability: HarnessCapabilities.Sync).WithTags(Tag)
            .Accepts<ApprovalSyncPush>("application/json")
            .Produces<SyncWriteResult>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest);
    }

    private static async Task<IResult> PullConversationsAsync(
        string subject, [FromQuery] long? after, [FromQuery] int? limit, HttpContext http, [FromServices] LocalHarness harness)
    {
        var page = await harness.PullConversationsAsync(PluginAuthentication.PluginOf(http), subject, after ?? 0, limit, http.RequestAborted);
        return page.Refusal is { } refusal ? HarnessEndpoints.Refusal(refusal) : Results.Json(page.Value!, AgentContractsJsonContext.Default.ConversationSyncPage);
    }

    private static async Task<IResult> PushConversationsAsync(string subject, HttpContext http, [FromServices] LocalHarness harness)
    {
        LiftBodyLimit(http);
        var push = await HarnessEndpoints.ReadAsync(http, AgentContractsJsonContext.Default.ConversationSyncPush);
        if (push is null)
            return HarnessEndpoints.Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "The body is not conversation entries.");

        var written = await harness.PushConversationsAsync(PluginAuthentication.PluginOf(http), subject, push, http.RequestAborted);
        return Written(written);
    }

    private static async Task<IResult> PullMemoryAsync(
        string subject, [FromQuery] long? after, [FromQuery] int? limit, HttpContext http, [FromServices] LocalHarness harness)
    {
        var page = await harness.PullMemoryAsync(subject, after ?? 0, limit, http.RequestAborted);
        return page.Refusal is { } refusal ? HarnessEndpoints.Refusal(refusal) : Results.Json(page.Value!, AgentContractsJsonContext.Default.KeyedSyncPage);
    }

    private static async Task<IResult> PushMemoryAsync(string subject, HttpContext http, [FromServices] LocalHarness harness)
    {
        var push = await HarnessEndpoints.ReadAsync(http, AgentContractsJsonContext.Default.KeyedSyncPush);
        if (push is null)
            return HarnessEndpoints.Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "The body is not memory entries.");

        return Written(await harness.PushMemoryAsync(subject, push, http.RequestAborted));
    }

    private static async Task<IResult> PullProfileAsync(
        string subject, [FromQuery] long? after, [FromQuery] int? limit, HttpContext http, [FromServices] LocalHarness harness)
    {
        var page = await harness.PullProfileAsync(PluginAuthentication.PluginOf(http), subject, after ?? 0, limit, http.RequestAborted);
        return page.Refusal is { } refusal ? HarnessEndpoints.Refusal(refusal) : Results.Json(page.Value!, AgentContractsJsonContext.Default.KeyedSyncPage);
    }

    private static async Task<IResult> PushProfileAsync(string subject, HttpContext http, [FromServices] LocalHarness harness)
    {
        var push = await HarnessEndpoints.ReadAsync(http, AgentContractsJsonContext.Default.KeyedSyncPush);
        if (push is null)
            return HarnessEndpoints.Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "The body is not profile entries.");

        return Written(await harness.PushProfileAsync(PluginAuthentication.PluginOf(http), subject, push, http.RequestAborted));
    }

    private static async Task<IResult> PullApprovalsAsync(
        string subject, [FromQuery] long? after, [FromQuery] int? limit, HttpContext http, [FromServices] LocalHarness harness)
    {
        var page = await harness.PullApprovalsAsync(PluginAuthentication.PluginOf(http), subject, after ?? 0, limit, http.RequestAborted);
        return page.Refusal is { } refusal ? HarnessEndpoints.Refusal(refusal) : Results.Json(page.Value!, AgentContractsJsonContext.Default.ApprovalSyncPage);
    }

    private static async Task<IResult> PushApprovalsAsync(string subject, HttpContext http, [FromServices] LocalHarness harness)
    {
        var push = await HarnessEndpoints.ReadAsync(http, AgentContractsJsonContext.Default.ApprovalSyncPush);
        if (push is null)
            return HarnessEndpoints.Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "The body is not approval entries.");

        return Written(await harness.PushApprovalsAsync(PluginAuthentication.PluginOf(http), subject, push, http.RequestAborted));
    }

    private static IResult Written(Answer<SyncWriteResult> written) =>
        written.Refusal is { } refusal ? HarnessEndpoints.Refusal(refusal) : Results.Json(written.Value!, AgentContractsJsonContext.Default.SyncWriteResult);

    // A page of conversation entries carries the attachments its turns name, which the route's usual cap does not hold.
    private static void LiftBodyLimit(HttpContext http)
    {
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodyLimit)
            bodyLimit.MaxRequestBodySize = MaxPushBytes;
    }
}
