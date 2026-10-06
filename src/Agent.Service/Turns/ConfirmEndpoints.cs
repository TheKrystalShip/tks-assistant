using System.Text.Json;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace TheKrystalShip.Agent.Service.Turns;

/// <summary>
/// A confirmation, read: why it is refused, or the work that carries it out.
/// </summary>
/// <param name="Refusal">The answer when nothing will run — an unknown token, an expired payload.</param>
/// <param name="Work">
/// Carries out what was agreed to, reporting steps as it goes, and answers with what a buffered caller is
/// handed and a streamed one's <c>result</c> frame carries.
/// </param>
public sealed record ConfirmPreparation(
    IResult? Refusal,
    Func<IProgress<ProgressEvent>, CancellationToken, Task<object>>? Work)
{
    public static ConfirmPreparation Refused(IResult refusal) => new(refusal, null);

    public static ConfirmPreparation Run(Func<IProgress<ProgressEvent>, CancellationToken, Task<object>> work) =>
        new(null, work);
}

/// <summary>
/// What a confirmation token redeems, and how it runs: the host's own proposals.
/// </summary>
/// <remarks>
/// Everything that can refuse — the token, who may redeem it, what it may still do, a payload that expired —
/// is decided in <see cref="PrepareAsync"/>, before anything is written, so a refusal is a clean status code
/// and only the work itself runs once the stream has begun.
/// </remarks>
public interface IAssistantConfirmations
{
    /// <param name="body">The whole request body, for what the host reads beyond the token.</param>
    ValueTask<ConfirmPreparation> PrepareAsync(
        HttpContext http, AssistantCaller caller, JsonElement body, CancellationToken ct);
}

/// <summary><c>POST /confirm</c>: carrying out a proposal, streamed or answered whole.</summary>
public static class ConfirmEndpoints
{
    public static RouteHandlerBuilder MapAssistantConfirm(this IEndpointRouteBuilder routes) =>
        routes.MapPost("/confirm", async (
            JsonElement body,
            HttpContext http,
            IAssistantCallers callers,
            IAssistantConfirmations confirmations,
            CancellationToken ct) =>
        {
            if (callers.Caller(http) is not { } caller)
                return Results.Unauthorized();

            var prepared = await confirmations.PrepareAsync(http, caller, body, ct);
            if (prepared.Refusal is not null)
                return prepared.Refusal;

            // Any confirmation can be slow and silent. A caller that opts into `Accept: text/event-stream`
            // gets progress steps, keep-alive heartbeats and a terminal `result` frame carrying the same answer
            // a buffered caller gets.
            var wantsStream = http.Request.Headers.Accept
                .Any(v => v is not null && v.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase));
            if (wantsStream)
            {
                await SseConfirmWriter.WriteAsync(http, prepared.Work!);
                return Results.Empty;
            }

            return Results.Ok(await prepared.Work!(new Progress<ProgressEvent>(_ => { }), ct));
        });
}
