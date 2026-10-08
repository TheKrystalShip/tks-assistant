using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Agent.Service.Memory;

/// <summary>
/// What the assistant remembers about the caller, as a person reads it: listing it, writing one by
/// hand, dropping one, and the bounds a surface writes within.
/// </summary>
/// <remarks>
/// <para>
/// <b>The owner is the conversation's,</b> resolved through <see cref="IAssistantCallers.Conversation"/>
/// and never composed here. Where the caller is speaking into a conversation several people share, these
/// address that conversation's memory — composing the owner per route is how one route ends up acting on
/// the caller's own memory while another acts on the room's.
/// </para>
/// <para>
/// <b>Memory is personal,</b> so all of them need only a caller: seeing, correcting and deleting what is
/// remembered about you needs no authority over anything else.
/// </para>
/// </remarks>
public static class MemoryEndpoints
{
    /// <summary>Maps <c>GET /memories</c>, <c>GET /memories/limits</c>, <c>PUT /memories/{key}</c> and <c>DELETE /memories/{key}</c>.</summary>
    public static IEndpointRouteBuilder MapAssistantMemory(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/memories", async (
            HttpContext http, IAssistantCallers callers, IMemoryStore memories, CancellationToken ct) =>
        {
            if (callers.Caller(http) is not { } caller)
                return Results.Unauthorized();

            var owner = callers.Conversation(http, caller, chatId: null).MemoryOwner;
            if (owner.Length == 0)
                return Unremembered();

            return Results.Ok((await memories.ListAsync(owner, ct)).Select(MemoryDto.From).ToArray());
        });

        // The bounds a surface writes within, so an editor's counters are read from the host rather than
        // restated in a client that cannot know when they change.
        routes.MapGet("/memories/limits", (HttpContext http, IAssistantCallers callers, IOptions<MemoryOptions> options) =>
            callers.Caller(http) is null
                ? Results.Unauthorized()
                : Results.Ok(new MemoryLimitsDto(
                    options.Value.MaxPerOwner, options.Value.MaxSummaryLength, options.Value.MaxBodyLength)));

        // Writing one by hand. Create and correct are the same call because that is what the store does:
        // a memory is revised by rewriting its key, so an edit verb here would be inventing a second
        // mechanism for the one the model already uses.
        //
        // Every refusal names the limit it hit and what to do about it, in the same terms the remember
        // tool refuses the model with — a person correcting a memory is owed the same sentence the
        // assistant gets.
        routes.MapPut("/memories/{key}", async (
            string key, MemoryWriteRequest request, HttpContext http,
            IAssistantCallers callers, IMemoryStore memories, IOptions<MemoryOptions> options,
            IOptions<AssistantConsumerOptions> consumer, CancellationToken ct) =>
        {
            if (callers.Caller(http) is not { } caller)
                return Results.Unauthorized();

            var owner = callers.Conversation(http, caller, chatId: null).MemoryOwner;
            if (owner.Length == 0)
                return Unremembered();

            // Sanitised exactly as the tool sanitises what the model writes, and idempotently, so a key
            // read out of the listing rewrites the row it was shown rather than filing a near-duplicate.
            var sanitized = MemoryKey.Sanitize(key);
            if (sanitized is null)
                return Results.BadRequest(new { error = "A memory needs a name made of letters and numbers." });

            var summary = request.Summary?.Trim();
            if (string.IsNullOrWhiteSpace(summary))
                return Results.BadRequest(new
                {
                    error = "A memory needs a summary — the one line the assistant reads back. State the fact "
                          + "itself, not that a note exists.",
                });

            var limits = options.Value;
            if (summary.Length > limits.MaxSummaryLength)
                return Results.BadRequest(new
                {
                    error = $"That summary is {summary.Length} characters and the limit is "
                          + $"{limits.MaxSummaryLength}. Shorten it to the fact itself and put the detail in the body.",
                });

            var body = request.Body?.Trim() ?? string.Empty;
            if (body.Length > limits.MaxBodyLength)
                return Results.BadRequest(new
                {
                    error = $"That body is {body.Length} characters and the limit is {limits.MaxBodyLength}. "
                          + "Keep what matters and drop the rest.",
                });

            // Origin null, which is what the record reserves for a memory a person entered themselves. It
            // applies to a correction too: once somebody has rewritten the sentence, it is theirs and no
            // longer an account of what some conversation concluded.
            var record = new MemoryRecord(
                sanitized, summary, body, DateTimeOffset.UtcNow, Origin: null, consumer.Value.Consumer);

            // A refusal here is only ever "this would be a NEW memory past the cap" — the store allows a
            // rewrite at the cap on purpose, so a full owner can still correct one that is wrong.
            if (!await memories.WriteAsync(owner, record, ct))
                return Results.Json(new
                {
                    error = $"You already have {limits.MaxPerOwner} memories, which is the limit. Forget one "
                          + "that no longer matters, then write this one again.",
                }, statusCode: StatusCodes.Status409Conflict);

            return Results.Ok(MemoryDto.From(record));
        });

        routes.MapDelete("/memories/{key}", async (
            string key, HttpContext http, IAssistantCallers callers, IMemoryStore memories, CancellationToken ct) =>
        {
            if (callers.Caller(http) is not { } caller)
                return Results.Unauthorized();

            var owner = callers.Conversation(http, caller, chatId: null).MemoryOwner;
            if (owner.Length == 0)
                return Unremembered();

            // Sanitised the same way the tool sanitises what the model writes, so a key shown in a listing
            // addresses the same row when it comes back. Idempotent: forgetting what is already forgotten
            // is the state the caller asked for, not an error to handle.
            var sanitized = MemoryKey.Sanitize(key);
            if (sanitized is not null)
                await memories.ForgetAsync(owner, sanitized, ct);

            return Results.NoContent();
        });

        return routes;
    }

    /// <summary>
    /// The answer where the host gives the conversation no memory: an owner of nobody is a key every such
    /// conversation would share, so nothing is read from it or written under it.
    /// </summary>
    private static IResult Unremembered() =>
        Results.Json(new { error = "Nothing is remembered in this conversation." }, statusCode: StatusCodes.Status409Conflict);
}
