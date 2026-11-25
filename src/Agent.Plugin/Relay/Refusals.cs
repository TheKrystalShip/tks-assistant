using System.Text.Json;

using Microsoft.AspNetCore.Http;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>
/// Turns the harness's refusals into the plugin's own: a status, a sentence a person can read and a
/// code a client acts on. A harness the plugin cannot use at all (unreachable, a key it rejects, a
/// model it cannot reach) is one answer to the person, <c>503 assistant-unavailable</c>.
/// </summary>
internal static class Refusals
{
    public const string Unavailable = "assistant-unavailable";

    public static (int Status, RefusalWire Body) Describe(HarnessException ex)
    {
        switch (ex.Error)
        {
            case HarnessException.Unreachable:
            case HarnessErrors.Unauthorized:
            case HarnessErrors.Forbidden:
            case HarnessErrors.ProfileUnknown:
            case HarnessErrors.ProfileInvalid:
            case HarnessErrors.PromptUnavailable:
            case HarnessErrors.BackendUnavailable:
            case "bad-response":
                return (StatusCodes.Status503ServiceUnavailable, new RefusalWire("The assistant is unavailable.", Unavailable));
            case HarnessErrors.QueueFull:
                return (StatusCodes.Status409Conflict, new RefusalWire(
                    "Too many turns are already waiting on this conversation. Wait for one to finish, or cancel one.",
                    HarnessErrors.QueueFull));
            case HarnessErrors.NothingToResume:
                return (StatusCodes.Status409Conflict, new RefusalWire(
                    "There is no unfinished turn to resume in this conversation.", HarnessErrors.NothingToResume));
            case HarnessErrors.NothingToContinue:
                return (StatusCodes.Status409Conflict, new RefusalWire(
                    "There is no interrupted turn to continue in this conversation.", HarnessErrors.NothingToContinue));
            case HarnessErrors.ConversationElsewhere:
                return (StatusCodes.Status409Conflict, new RefusalWire(
                    "This conversation runs on another device. Move it here to continue it here.",
                    HarnessErrors.ConversationElsewhere, ex.Home));
            case HarnessErrors.TurnRunning:
                return (StatusCodes.Status409Conflict, new RefusalWire(
                    "A turn is running on this conversation. Wait for it to end, or cancel it.", HarnessErrors.TurnRunning));
            case HarnessErrors.BadRequest:
                return (StatusCodes.Status400BadRequest, new RefusalWire(
                    ex.Problems.Count > 0 ? string.Join("; ", ex.Problems) : ex.Detail ?? "The request is not valid.",
                    HarnessErrors.BadRequest));
            case HarnessErrors.AttachmentRefused:
                return (ex.Status == StatusCodes.Status413PayloadTooLarge ? ex.Status : StatusCodes.Status400BadRequest,
                    new RefusalWire(ex.Detail ?? "That file cannot be attached.", HarnessErrors.AttachmentRefused));
            case HarnessErrors.MemoryFull:
                return (StatusCodes.Status409Conflict, new RefusalWire(
                    ex.Detail ?? "The most memories allowed are already held. Forget one that no longer matters, then write this one again.",
                    HarnessErrors.MemoryFull));
            case HarnessErrors.SpeechUnavailable:
                return (StatusCodes.Status503ServiceUnavailable, new RefusalWire(
                    ex.Detail ?? "Speech is not available.", HarnessErrors.SpeechUnavailable));
            case HarnessErrors.SpeechFailed:
                return (StatusCodes.Status502BadGateway, new RefusalWire(
                    ex.Detail ?? "The speech engine could not do that.", HarnessErrors.SpeechFailed));
            case HarnessErrors.NotFound:
            case HarnessErrors.TurnUnknown:
                return (StatusCodes.Status404NotFound, new RefusalWire(ex.Detail ?? "There is no such thing.", ex.Error));
            default:
                return (StatusCodes.Status502BadGateway, new RefusalWire("The assistant could not do that.", ex.Error));
        }
    }

    /// <summary>Whether the refusal means the plugin is misconfigured or the harness is down, which an operator acts on.</summary>
    public static bool IsOperational(HarnessException ex) =>
        ex.Error is HarnessException.Unreachable or HarnessErrors.Unauthorized or HarnessErrors.Forbidden
            or HarnessErrors.ProfileInvalid or HarnessErrors.PromptUnavailable or HarnessErrors.BackendUnavailable;

    public static Task WriteAsync(HttpResponse response, int status, RefusalWire body)
    {
        response.StatusCode = status;
        response.ContentType = "application/json";
        return response.Body.WriteAsync(
            JsonSerializer.SerializeToUtf8Bytes(body, RelayJsonContext.Default.RefusalWire)).AsTask();
    }

    public static Task WriteAsync(HttpResponse response, int status, string error, string code) =>
        WriteAsync(response, status, new RefusalWire(error, code));
}
