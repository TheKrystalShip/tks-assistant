using System.Text.Json;

using Microsoft.AspNetCore.Http;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Assistant.Front.Harness;
using TheKrystalShip.Assistant.Front.Identity;
using TheKrystalShip.Hosting;

namespace TheKrystalShip.Assistant.Front.Relay;

/// <summary>
/// The wire contract's own error codes, which the front answers from a person's sign-in and grant
/// (<c>reference/assistant-wire-contract.md</c>).
/// </summary>
internal static class WireErrors
{
    /// <summary>The person does not hold the agent's product, so the agent is not theirs to reach.</summary>
    public const string NotEntitled = "not-entitled";

    /// <summary>The person's grant has ended: the agent cannot act for them until they sign in again.</summary>
    public const string GrantEnded = "grant-ended";
}

/// <summary>
/// Turns refusals into the wire contract's: a status, a sentence a person can read and a code a client acts on. A harness
/// the front cannot use at all (unreachable, a model it cannot reach) is one answer to the person,
/// <c>503 assistant-unavailable</c>.
/// </summary>
internal static class Refusals
{
    public const string Unavailable = PersonRefusals.Unavailable;

    public static (int Status, RefusalBody Body) Describe(HarnessException ex)
    {
        // A harness that does not answer, or not as itself, is to a person one that is away.
        var error = ex.Error is HarnessException.Unreachable or "bad-response" ? HarnessErrors.BackendUnavailable : ex.Error;
        var (status, sentence, code) = PersonRefusals.Of(error, ex.Detail, ex.Problems, ex.Status);
        return (status, new RefusalBody(sentence, code));
    }

    /// <summary>Whether the refusal means the front is misconfigured or the harness is down, which an operator acts on.</summary>
    public static bool IsOperational(HarnessException ex) =>
        ex.Error is HarnessException.Unreachable or HarnessErrors.NotLocal or HarnessErrors.Forbidden
            or HarnessErrors.ProfileInvalid or HarnessErrors.PromptUnavailable or HarnessErrors.BackendUnavailable
            or HarnessErrors.AgentUnavailable or HarnessErrors.AgentUnknown;

    public static Task WriteAsync(HttpResponse response, SignInException ex)
    {
        if (ex.Status == StatusCodes.Status401Unauthorized)
            response.Headers.WWWAuthenticate = "Bearer";
        return WriteAsync(response, ex.Status, ex.Message, ex.Code);
    }

    public static Task WriteAsync(HttpResponse response, int status, RefusalBody body)
    {
        response.StatusCode = status;
        response.ContentType = "application/json";
        return response.Body.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(body, FrontJsonContext.Default.RefusalBody)).AsTask();
    }

    public static Task WriteAsync(HttpResponse response, int status, string error, string code) =>
        WriteAsync(response, status, new RefusalBody(error, code));
}
