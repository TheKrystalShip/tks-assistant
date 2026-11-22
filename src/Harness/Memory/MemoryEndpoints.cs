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
/// memory by hand, dropping one, and the bounds a memory is written within.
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
            .WithName("listMemories").PersonReachable().WithTags(Tag)
            .Produces<MemoryList>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest);

        routes.MapGet(HarnessRoutes.MemoryLimits, GetLimits)
            .WithName("memoryLimits").PersonReachable().WithTags(Tag)
            .Produces<MemoryLimits>();

        routes.MapPut("/people/{subject}/memories/{key}", PutAsync)
            .WithName("writeMemory").PersonReachable().WithTags(Tag)
            .Accepts<MemoryWrite>("application/json")
            .Produces<MemoryEntry>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest)
            .Produces<HarnessError>(StatusCodes.Status409Conflict);

        routes.MapDelete("/people/{subject}/memories/{key}", DeleteAsync)
            .WithName("forgetMemory").PersonReachable().WithTags(Tag)
            .Produces(StatusCodes.Status204NoContent)
            .Produces<HarnessError>(StatusCodes.Status400BadRequest);
    }

    private static async Task<IResult> ListAsync(string subject, HttpContext http, [FromServices] LocalHarness harness)
    {
        var listed = await harness.ListMemoriesAsync(subject, http.RequestAborted);
        return listed.Refusal is { } refusal
            ? HarnessEndpoints.Refusal(refusal)
            : Results.Json(listed.Value!, AgentContractsJsonContext.Default.MemoryList);
    }

    private static IResult GetLimits([FromServices] IOptions<MemoryOptions> options) =>
        Results.Json(
            new MemoryLimits
            {
                MaxPerPerson = options.Value.MaxPerOwner,
                MaxSummaryLength = options.Value.MaxSummaryLength,
                MaxBodyLength = options.Value.MaxBodyLength,
            },
            AgentContractsJsonContext.Default.MemoryLimits);

    // Create and correct are one call because that is what the store does: a memory is revised by
    // rewriting its key.
    private static async Task<IResult> PutAsync(string subject, string key, HttpContext http, [FromServices] LocalHarness harness)
    {
        var request = await HarnessEndpoints.ReadAsync(http, AgentContractsJsonContext.Default.MemoryWrite);
        if (request is null)
            return Bad("The body is not a memory.");

        var written = await harness.WriteMemoryAsync(PluginAuthentication.PluginOf(http), subject, key, request, http.RequestAborted);
        return written.Refusal is { } refusal
            ? HarnessEndpoints.Refusal(refusal)
            : Results.Json(written.Value!, AgentContractsJsonContext.Default.MemoryEntry);
    }

    private static async Task<IResult> DeleteAsync(string subject, string key, HttpContext http, [FromServices] LocalHarness harness) =>
        HarnessEndpoints.NoContentOr(await harness.ForgetMemoryAsync(subject, key, http.RequestAborted));

    internal static MemoryEntry EntryOf(MemoryRecord memory) => LocalHarness.MemoryEntryOf(memory);

    private static IResult Bad(string message) =>
        HarnessEndpoints.Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, message);

    private static IResult NoSubject() => Bad("The person's subject is required.");
}
