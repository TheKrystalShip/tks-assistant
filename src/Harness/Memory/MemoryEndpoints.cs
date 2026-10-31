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

    private static async Task<IResult> ListAsync(string subject, HttpContext http, [FromServices] IMemoryStore memories)
    {
        if (string.IsNullOrWhiteSpace(subject))
            return NoSubject();

        var standing = await memories.ListAsync(subject, http.RequestAborted);
        return Results.Json(
            new MemoryList { Memories = [.. standing.Select(EntryOf)] },
            AgentContractsJsonContext.Default.MemoryList);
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
    private static async Task<IResult> PutAsync(
        string subject,
        string key,
        HttpContext http,
        [FromServices] IMemoryStore memories,
        [FromServices] IOptions<MemoryOptions> options)
    {
        if (string.IsNullOrWhiteSpace(subject))
            return NoSubject();

        var request = await HarnessEndpoints.ReadAsync(http, AgentContractsJsonContext.Default.MemoryWrite);
        if (request is null)
            return Bad("The body is not a memory.");

        // Sanitised as the tool sanitises what the model writes, and idempotently, so a key read out of a
        // listing rewrites the row it was shown rather than filing a near-duplicate.
        if (MemoryKey.Sanitize(key) is not { } sanitized)
            return Bad("A memory needs a name made of letters and numbers.");

        var limits = options.Value;
        var summary = request.Summary?.Trim();
        if (string.IsNullOrWhiteSpace(summary))
            return Bad("A memory needs a summary: the one line the assistant reads back. State the fact itself, not that a note exists.");
        if (summary.Length > limits.MaxSummaryLength)
            return Bad(
                $"That summary is {summary.Length} characters and the limit is {limits.MaxSummaryLength}. "
                + "Shorten it to the fact itself and put the detail in the body.");

        var body = request.Body?.Trim() ?? "";
        if (body.Length > limits.MaxBodyLength)
            return Bad($"That body is {body.Length} characters and the limit is {limits.MaxBodyLength}. Keep what matters and drop the rest.");

        // Origin null is what the record reserves for a memory a person entered themselves. It applies to
        // a correction too: once somebody has rewritten the sentence it is theirs.
        var record = new MemoryRecord(
            sanitized, summary, body, DateTimeOffset.UtcNow, Origin: null, PluginAuthentication.PluginOf(http));

        // A refusal here is only ever "a new memory past the cap"; the store lets a rewrite through at the
        // cap so a full person can still correct one that is wrong.
        if (!await memories.WriteAsync(subject, record, http.RequestAborted))
            return HarnessEndpoints.Refusal(
                StatusCodes.Status409Conflict,
                HarnessErrors.MemoryFull,
                $"This person already has {limits.MaxPerOwner} memories, which is the limit. "
                + "Forget one that no longer matters, then write this one again.");

        return Results.Json(EntryOf(record), AgentContractsJsonContext.Default.MemoryEntry);
    }

    // Forgetting what is already forgotten is the state the caller asked for, not an error.
    private static async Task<IResult> DeleteAsync(
        string subject, string key, HttpContext http, [FromServices] IMemoryStore memories)
    {
        if (string.IsNullOrWhiteSpace(subject))
            return NoSubject();

        if (MemoryKey.Sanitize(key) is { } sanitized)
            await memories.ForgetAsync(subject, sanitized, http.RequestAborted);
        return Results.NoContent();
    }

    internal static MemoryEntry EntryOf(MemoryRecord memory) => new()
    {
        Key = memory.Key,
        Summary = memory.Summary,
        Body = memory.Body,
        WrittenAt = memory.WrittenAt,
        Source = memory.Origin is null ? "person" : "conversation",
        Plugin = memory.Plugin,
    };

    private static IResult Bad(string message) =>
        HarnessEndpoints.Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, message);

    private static IResult NoSubject() => Bad("The person's subject is required.");
}
