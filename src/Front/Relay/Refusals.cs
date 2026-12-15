using System.Text.Json;

using Microsoft.AspNetCore.Http;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Assistant.Front.Harness;
using TheKrystalShip.Assistant.Front.Identity;

namespace TheKrystalShip.Assistant.Front.Relay;

/// <summary>
/// Turns refusals into the wire contract's: a status, a sentence a person can read and a code a client acts on. A harness
/// the front cannot use at all (unreachable, a key it rejects, a model it cannot reach) is one answer to the person,
/// <c>503 assistant-unavailable</c>.
/// </summary>
internal static class Refusals
{
    public const string Unavailable = "assistant-unavailable";

    public static (int Status, RefusalBody Body) Describe(HarnessException ex)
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
            case HarnessErrors.AgentUnavailable:
            case HarnessErrors.AgentUnknown:
            case "bad-response":
                return (StatusCodes.Status503ServiceUnavailable, new RefusalBody("The assistant is unavailable.", Unavailable));
            case HarnessErrors.IdentityUnavailable:
                return (StatusCodes.Status502BadGateway, new RefusalBody(
                    "Sign-in is unavailable right now. Try again in a moment.", "upstream-unavailable"));
            case HarnessErrors.NotEntitled:
                return (StatusCodes.Status403Forbidden, new RefusalBody("You may not use this assistant.", HarnessErrors.NotEntitled));
            case HarnessErrors.ConfirmationForeign:
                return (StatusCodes.Status403Forbidden, new RefusalBody("That change is not yours to decide.", HarnessErrors.ConfirmationForeign));
            case HarnessErrors.GrantEnded:
                return (StatusCodes.Status409Conflict, new RefusalBody(
                    "The assistant cannot act for you until you sign in again.", HarnessErrors.GrantEnded));
            case HarnessErrors.QueueFull:
                return (StatusCodes.Status409Conflict, new RefusalBody(
                    "Too many turns are already waiting on this conversation. Wait for one to finish, or cancel one.", HarnessErrors.QueueFull));
            case HarnessErrors.NothingToResume:
                return (StatusCodes.Status409Conflict, new RefusalBody(
                    "There is no unfinished turn to resume in this conversation.", HarnessErrors.NothingToResume));
            case HarnessErrors.NothingToContinue:
                return (StatusCodes.Status409Conflict, new RefusalBody(
                    "There is no interrupted turn to continue in this conversation.", HarnessErrors.NothingToContinue));
            case HarnessErrors.RewindUnknown:
                return (StatusCodes.Status400BadRequest, new RefusalBody(
                    "The conversation holds no such message to go back to.", HarnessErrors.RewindUnknown));
            case HarnessErrors.TurnRunning:
                return (StatusCodes.Status409Conflict, new RefusalBody(
                    "A turn is running on this conversation. Wait for it to end, or cancel it.", HarnessErrors.TurnRunning));
            case HarnessErrors.BadRequest:
                return (StatusCodes.Status400BadRequest, new RefusalBody(
                    ex.Problems.Count > 0 ? string.Join("; ", ex.Problems) : ex.Detail ?? "The request is not valid.", HarnessErrors.BadRequest));
            case HarnessErrors.Conflict:
                return (StatusCodes.Status409Conflict, new RefusalBody(ex.Detail ?? "That already exists.", HarnessErrors.Conflict));
            case HarnessErrors.AttachmentRefused:
                return (ex.Status == StatusCodes.Status413PayloadTooLarge ? ex.Status : StatusCodes.Status400BadRequest,
                    new RefusalBody(ex.Detail ?? "That file cannot be attached.", HarnessErrors.AttachmentRefused));
            case HarnessErrors.ImagesUnavailable:
                return (StatusCodes.Status503ServiceUnavailable, new RefusalBody(ex.Detail ?? "Pictures are not available.", HarnessErrors.ImagesUnavailable));
            case HarnessErrors.VoiceClosed:
                // A read of the session answers 404 when none stands; an utterance or a keep-alive to none is a conflict.
                return (ex.Status == StatusCodes.Status404NotFound ? StatusCodes.Status404NotFound : StatusCodes.Status409Conflict,
                    new RefusalBody("There is no voice session open. Open one to talk.", HarnessErrors.VoiceClosed));
            case HarnessErrors.SpeechUnavailable:
                return (StatusCodes.Status503ServiceUnavailable, new RefusalBody(ex.Detail ?? "Speech is not available.", HarnessErrors.SpeechUnavailable));
            case HarnessErrors.SpeechFailed:
                return (StatusCodes.Status502BadGateway, new RefusalBody(ex.Detail ?? "The speech engine could not do that.", HarnessErrors.SpeechFailed));
            case HarnessErrors.PermissionUnknown:
            case HarnessErrors.PermissionReplied:
                return (StatusCodes.Status404NotFound, new RefusalBody("Nothing of yours waits on that answer.", HarnessErrors.PermissionUnknown));
            case HarnessErrors.NotFound:
            case HarnessErrors.TurnUnknown:
            case HarnessErrors.InputUnknown:
                return (StatusCodes.Status404NotFound, new RefusalBody(ex.Detail ?? "There is no such thing.", ex.Error));
            default:
                return (StatusCodes.Status502BadGateway, new RefusalBody("The assistant could not do that.", ex.Error));
        }
    }

    /// <summary>Whether the refusal means the front is misconfigured or the harness is down, which an operator acts on.</summary>
    public static bool IsOperational(HarnessException ex) =>
        ex.Error is HarnessException.Unreachable or HarnessErrors.Unauthorized or HarnessErrors.Forbidden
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
