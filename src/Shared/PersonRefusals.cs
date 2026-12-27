using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Hosting;

/// <summary>
/// A refusal of the harness's as a person's surface is told it: a status, a sentence they can read and a code the surface acts
/// on. A harness that cannot be used at all (a model it cannot reach, an agent that is away) is one answer to a person,
/// <c>503 assistant-unavailable</c>.
/// </summary>
internal static class PersonRefusals
{
    public const string Unavailable = "assistant-unavailable";

    /// <param name="error">One of <see cref="HarnessErrors"/>.</param>
    /// <param name="message">The harness's own sentence, when it gave one.</param>
    /// <param name="problems">Each fault of a request it found invalid.</param>
    /// <param name="given">The status it answered with, where there was one.</param>
    public static (int Status, string Sentence, string Code) Of(
        string error, string? message = null, IReadOnlyList<string>? problems = null, int given = 0) => error switch
    {
        HarnessErrors.NotLocal or HarnessErrors.Forbidden or HarnessErrors.ProfileUnknown or HarnessErrors.ProfileInvalid
            or HarnessErrors.PromptUnavailable or HarnessErrors.BackendUnavailable or HarnessErrors.AgentUnavailable
            or HarnessErrors.AgentUnknown => (503, "The assistant is unavailable.", Unavailable),
        HarnessErrors.ConfirmationForeign => (403, "That change is not yours to decide.", error),
        HarnessErrors.ConfirmationUnknown => (404, "There is nothing waiting under that handle.", error),
        HarnessErrors.ConfirmationHandled => (409, "That change was already decided.", error),
        HarnessErrors.QueueFull => (409, "Too many turns are already waiting on this conversation. Wait for one to finish, or cancel one.", error),
        HarnessErrors.NothingToResume => (409, "There is no unfinished turn to resume in this conversation.", error),
        HarnessErrors.NothingToContinue => (409, "There is no interrupted turn to continue in this conversation.", error),
        HarnessErrors.RewindUnknown => (400, "The conversation holds no such message to go back to.", error),
        HarnessErrors.TurnRunning => (409, "A turn is running on this conversation. Wait for it to end, or cancel it.", error),
        HarnessErrors.BadRequest => (400, problems is { Count: > 0 } ? string.Join("; ", problems) : message ?? "The request is not valid.", error),
        HarnessErrors.Conflict => (409, message ?? "That already exists.", error),
        HarnessErrors.StorageFull => (409, message ?? "Your files here take as much as they may. Delete a chat or something remembered with a file first.", error),
        HarnessErrors.MemoryOff => (409, "This assistant remembers nothing about you, so nothing was saved.", error),
        HarnessErrors.PastConversationsOff => (409, message ?? "This assistant searches no past conversations.", error),
        HarnessErrors.AttachmentRefused => (given == 413 ? 413 : 400, message ?? "That file cannot be attached.", error),
        HarnessErrors.ImagesUnavailable => (503, message ?? "Pictures are not available.", error),
        HarnessErrors.VoiceClosed => (409, "There is no voice session open. Open one to talk.", error),
        HarnessErrors.SpeechUnavailable => (503, message ?? "Speech is not available.", error),
        HarnessErrors.SpeechFailed => (502, message ?? "The speech engine could not do that.", error),
        HarnessErrors.PermissionUnknown or HarnessErrors.PermissionReplied =>
            (404, "Nothing of yours waits on that answer.", HarnessErrors.PermissionUnknown),
        HarnessErrors.NotFound or HarnessErrors.TurnUnknown or HarnessErrors.InputUnknown => (404, message ?? "There is no such thing.", error),
        _ => (502, "The assistant could not do that.", error),
    };
}
