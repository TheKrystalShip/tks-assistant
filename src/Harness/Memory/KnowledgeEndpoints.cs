using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Auth;

namespace TheKrystalShip.Harness.Memory;

/// <summary>
/// The agent's knowledge, as the front relays it: reading the confirmed sections, the write-ups waiting for confirmation,
/// writing one section by hand, removing one, and confirming or discarding a write-up. The agent is the caller's, as
/// the memory routes' is; who may manage the knowledge is the front's gate, not the harness's.
/// </summary>
internal static class KnowledgeEndpoints
{
    public static void MapKnowledge(this IEndpointRouteBuilder routes)
    {
        const string Tag = "knowledge";

        routes.MapGet(HarnessRoutes.Knowledge, ListAsync)
            .WithName("listKnowledge").WithTags(Tag)
            .Produces<KnowledgeList>();

        routes.MapGet(HarnessRoutes.KnowledgeDraftList, DraftsAsync)
            .WithName("listKnowledgeDrafts").WithTags(Tag)
            .Produces<KnowledgeDrafts>();

        routes.MapPut($"{HarnessRoutes.Knowledge}/{{key}}", PutAsync)
            .WithName("writeKnowledge").WithTags(Tag)
            .Accepts<KnowledgeWrite>("application/json")
            .Produces<KnowledgeSection>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest)
            .Produces<HarnessError>(StatusCodes.Status409Conflict);

        routes.MapDelete($"{HarnessRoutes.Knowledge}/{{key}}", DeleteAsync)
            .WithName("deleteKnowledge").WithTags(Tag)
            .Produces(StatusCodes.Status204NoContent)
            .Produces<HarnessError>(StatusCodes.Status404NotFound);

        routes.MapPost($"{HarnessRoutes.Knowledge}/write-ups/{{id}}/confirm", ConfirmAsync)
            .WithName("confirmKnowledgeWriteUp").WithTags(Tag)
            .Produces<KnowledgeList>()
            .Produces<HarnessError>(StatusCodes.Status404NotFound);

        routes.MapDelete($"{HarnessRoutes.Knowledge}/write-ups/{{id}}", DiscardAsync)
            .WithName("discardKnowledgeWriteUp").WithTags(Tag)
            .Produces(StatusCodes.Status204NoContent);
    }

    private static async Task<IResult> ListAsync(HttpContext http, [FromServices] LocalHarness harness) =>
        Results.Json((await harness.KnowledgeAsync(FrontAuthentication.AgentOf(http), http.RequestAborted)).Value!,
            AgentContractsJsonContext.Default.KnowledgeList);

    private static async Task<IResult> DraftsAsync(HttpContext http, [FromServices] LocalHarness harness) =>
        Results.Json((await harness.KnowledgeDraftsAsync(FrontAuthentication.AgentOf(http), http.RequestAborted)).Value!,
            AgentContractsJsonContext.Default.KnowledgeDrafts);

    private static async Task<IResult> PutAsync(string key, HttpContext http, [FromServices] LocalHarness harness)
    {
        var request = await HarnessEndpoints.ReadAsync(http, AgentContractsJsonContext.Default.KnowledgeWrite);
        if (request is null)
            return HarnessEndpoints.Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "The body is not a section.");

        var written = await harness.WriteKnowledgeAsync(FrontAuthentication.AgentOf(http), key, request, http.RequestAborted);
        return written.Refusal is { } refusal
            ? HarnessEndpoints.Refusal(refusal)
            : Results.Json(written.Value!, AgentContractsJsonContext.Default.KnowledgeSection);
    }

    private static async Task<IResult> DeleteAsync(string key, HttpContext http, [FromServices] LocalHarness harness) =>
        HarnessEndpoints.NoContentOr(await harness.DeleteKnowledgeAsync(FrontAuthentication.AgentOf(http), key, http.RequestAborted));

    private static async Task<IResult> ConfirmAsync(string id, HttpContext http, [FromServices] LocalHarness harness)
    {
        var confirmed = await harness.ConfirmWriteUpAsync(FrontAuthentication.AgentOf(http), id, http.RequestAborted);
        return confirmed.Refusal is { } refusal
            ? HarnessEndpoints.Refusal(refusal)
            : Results.Json(confirmed.Value!, AgentContractsJsonContext.Default.KnowledgeList);
    }

    private static async Task<IResult> DiscardAsync(string id, HttpContext http, [FromServices] LocalHarness harness) =>
        HarnessEndpoints.NoContentOr(await harness.DiscardWriteUpAsync(FrontAuthentication.AgentOf(http), id, http.RequestAborted));
}
