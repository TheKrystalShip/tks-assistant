using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Auth;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Memory;

/// <summary>
/// What the assistant remembers about a person, as the plugin relays it to them: listing it, writing one
/// memory by hand, reading one's pictures and answering the day the reading proposed, dropping one, and the bounds a
/// memory is written within.
/// </summary>
/// <remarks>
/// <para>
/// <b>One memory per person, shared by every plugin.</b> The person is the subject in the route. Any
/// plugin may list, write and delete a person's memories; a write records the plugin that made it, and a
/// listing says which plugin wrote each one.
/// </para>
/// <para>
/// A write is refused in the same words the <c>remember</c> tool refuses the model with, because a person
/// correcting a memory is owed the sentence the assistant gets.
/// </para>
/// </remarks>
internal static class MemoryEndpoints
{
    public static void MapMemory(this IEndpointRouteBuilder routes)
    {
        const string Tag = "memory";

        routes.MapGet("/people/{subject}/memories", ListAsync)
            .WithName("listMemories").WithTags(Tag)
            .Produces<MemoryList>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest);

        routes.MapGet(HarnessRoutes.MemoryLimits, GetLimits)
            .WithName("memoryLimits").WithTags(Tag)
            .Produces<MemoryLimits>();

        routes.MapPut("/people/{subject}/memories/{key}", PutAsync)
            .WithName("writeMemory").WithTags(Tag)
            .Accepts<MemoryWrite>("application/json")
            .Produces<MemoryEntry>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest)
            .Produces<HarnessError>(StatusCodes.Status409Conflict);

        routes.MapGet("/people/{subject}/memories/{key}/files/{fileId}", ReadFileAsync)
            .WithName("readMemoryFile").WithTags(Tag)
            .Produces(StatusCodes.Status200OK)
            .Produces<HarnessError>(StatusCodes.Status404NotFound);

        routes.MapPost("/people/{subject}/memories/{key}/read", ReadAsync)
            .WithName("readMemory").WithTags(Tag)
            .Produces<MemoryEntry>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest)
            .Produces<HarnessError>(StatusCodes.Status404NotFound)
            .Produces<HarnessError>(StatusCodes.Status503ServiceUnavailable);

        routes.MapPost("/people/{subject}/memories/{key}/proposal", AnswerProposalAsync)
            .WithName("answerMemoryProposal").WithTags(Tag)
            .Accepts<MemoryProposalAnswer>("application/json")
            .Produces<MemoryEntry>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest)
            .Produces<HarnessError>(StatusCodes.Status404NotFound);

        routes.MapPost("/people/{subject}/memories/{key}/end", EndAsync)
            .WithName("endMemory").WithTags(Tag)
            .Produces<MemoryEntry>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest)
            .Produces<HarnessError>(StatusCodes.Status404NotFound);

        routes.MapDelete("/people/{subject}/memories/{key}", DeleteAsync)
            .WithName("forgetMemory").WithTags(Tag)
            .Produces(StatusCodes.Status204NoContent)
            .Produces<HarnessError>(StatusCodes.Status400BadRequest);
    }

    private static async Task<IResult> ListAsync(string subject, HttpContext http, [FromServices] LocalHarness harness)
    {
        var listed = await harness.ListMemoriesAsync(FrontAuthentication.AgentOf(http), subject, http.RequestAborted);
        return listed.Refusal is { } refusal
            ? HarnessEndpoints.Refusal(refusal)
            : Results.Json(listed.Value!, AgentContractsJsonContext.Default.MemoryList);
    }

    private static IResult GetLimits([FromServices] IOptions<MemoryOptions> options) =>
        Results.Json(
            new MemoryLimits { MaxSummaryLength = options.Value.MaxSummaryLength },
            AgentContractsJsonContext.Default.MemoryLimits);

    // Create and correct are one call because that is what the store does: a memory is revised by
    // rewriting its key.
    private static async Task<IResult> PutAsync(string subject, string key, HttpContext http, [FromServices] LocalHarness harness)
    {
        var request = await HarnessEndpoints.ReadAsync(http, AgentContractsJsonContext.Default.MemoryWrite);
        if (request is null)
            return Bad("The body is not a memory.");

        var written = await harness.WriteMemoryAsync(FrontAuthentication.AgentOf(http), subject, key, request, http.RequestAborted);
        return written.Refusal is { } refusal
            ? HarnessEndpoints.Refusal(refusal)
            : Results.Json(written.Value!, AgentContractsJsonContext.Default.MemoryEntry);
    }

    private static async Task<IResult> ReadAsync(string subject, string key, HttpContext http, [FromServices] LocalHarness harness)
    {
        var read = await harness.ReadMemoryAsync(FrontAuthentication.AgentOf(http), subject, key, http.RequestAborted);
        return read.Refusal is { } refusal
            ? HarnessEndpoints.Refusal(refusal)
            : Results.Json(read.Value!, AgentContractsJsonContext.Default.MemoryEntry);
    }

    private static async Task<IResult> AnswerProposalAsync(string subject, string key, HttpContext http, [FromServices] LocalHarness harness)
    {
        var request = await HarnessEndpoints.ReadAsync(http, AgentContractsJsonContext.Default.MemoryProposalAnswer);
        if (request is null)
            return Bad("The body is an answer: { accept, day? }.");

        var answered = await harness.AnswerMemoryProposalAsync(FrontAuthentication.AgentOf(http), subject, key, request, http.RequestAborted);
        return answered.Refusal is { } refusal
            ? HarnessEndpoints.Refusal(refusal)
            : Results.Json(answered.Value!, AgentContractsJsonContext.Default.MemoryEntry);
    }

    // The person is done with the entry: it holds until today in their zone, and no reminder of it is owed.
    private static async Task<IResult> EndAsync(string subject, string key, HttpContext http, [FromServices] LocalHarness harness)
    {
        var ended = await harness.EndMemoryAsync(FrontAuthentication.AgentOf(http), subject, key, http.RequestAborted);
        return ended.Refusal is { } refusal
            ? HarnessEndpoints.Refusal(refusal)
            : Results.Json(ended.Value!, AgentContractsJsonContext.Default.MemoryEntry);
    }

    private static async Task<IResult> ReadFileAsync(
        string subject, string key, string fileId, HttpContext http, [FromServices] LocalHarness harness)
    {
        var read = await harness.ReadMemoryFileAsync(FrontAuthentication.AgentOf(http), subject, key, fileId, http.RequestAborted);
        return read.Refusal is { } refusal
            ? HarnessEndpoints.Refusal(refusal)
            : Results.Bytes(read.Value!.Bytes, read.Value.MimeType);
    }

    private static async Task<IResult> DeleteAsync(string subject, string key, HttpContext http, [FromServices] LocalHarness harness) =>
        HarnessEndpoints.NoContentOr(await harness.ForgetMemoryAsync(FrontAuthentication.AgentOf(http), subject, key, http.RequestAborted));

    private static IResult Bad(string message) =>
        HarnessEndpoints.Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, message);

    private static IResult NoSubject() => Bad("The person's subject is required.");
}
