using System.Text.Json;

namespace TheKrystalShip.Agent.Service.Push;

/// <summary>
/// What a waiting action reads as on a lock screen, and the payload that carries it.
/// </summary>
/// <remarks>
/// The verb is the host's (<see cref="IConfirmationPushHost{TAction}.Describe"/>), the same word every
/// one of its surfaces names the action by — a notification that calls it something the chat does not
/// is a notification about a different action as far as the reader is concerned.
/// </remarks>
public static class ConfirmationNotice
{
    /// <summary>The one line that has to make sense on a locked phone.</summary>
    /// <remarks>
    /// It names the operation and its subject, because those are what somebody deciding needs and they
    /// are what fits. What it never carries is the action's payload — both because none of it fits and
    /// because a notification is delivered through a push service and rendered by an OS, neither of
    /// which is somewhere a host's contents belong.
    /// </remarks>
    public static string Title(PushedActionWords words) => $"{Sentence(words.Verb)} {words.Subject}?";

    /// <summary>The body: what is being asked, and by when.</summary>
    /// <remarks>
    /// The deadline is stated because it is short and real. A notification that hides it is one
    /// somebody reads at leisure and acts on too late — having been told nothing that would have made
    /// them hurry.
    /// </remarks>
    public static string Body(DateTimeOffset expiresAt, DateTimeOffset now)
    {
        var left = expiresAt - now;
        if (left <= TimeSpan.Zero)
            return "This has expired.";

        var minutes = (int)Math.Ceiling(left.TotalMinutes);
        var window = minutes <= 1 ? "under a minute" : $"about {minutes} minutes";
        return $"The assistant staged this and is waiting on you — you have {window} to decide.";
    }

    /// <summary>The encrypted body the service worker parses.</summary>
    /// <remarks>
    /// <paramref name="confirmHandle"/> and <paramref name="cancelHandle"/> are capabilities, which is
    /// the reason this travels encrypted end to end: RFC 8291 means the push service routing it holds
    /// ciphertext it cannot read. The <c>tag</c> names the action's handle so a second notification
    /// about the same action replaces the first rather than stacking under it.
    /// </remarks>
    public static byte[] Payload(
        string handle,
        PushedActionWords words,
        DateTimeOffset expiresAt,
        string confirmHandle,
        string cancelHandle,
        string tag,
        DateTimeOffset now)
    {
        var payload = new
        {
            kind = "confirmation",
            title = Title(words),
            body = Body(expiresAt, now),
            expiresAt = expiresAt.ToString("O"),
            tag = tag + ":" + handle,
            confirm = confirmHandle,
            cancel = cancelHandle,
        };
        return JsonSerializer.SerializeToUtf8Bytes(payload);
    }

    /// <summary>The verdict on an action approved from a notification.</summary>
    /// <remarks>
    /// It carries no handles, because there is nothing left to decide — which is what the service
    /// worker keys on to draw it without buttons. The tag is the action's, so the answer REPLACES the
    /// question on the shade rather than sitting under a stale set of buttons for something already
    /// done.
    /// </remarks>
    public static byte[] OutcomePayload(string title, string body, string handle, string tag)
    {
        var payload = new
        {
            kind = "outcome",
            title,
            body,
            tag = tag + ":" + handle,
        };
        return JsonSerializer.SerializeToUtf8Bytes(payload);
    }

    /// <summary><paramref name="verb"/> with its first letter raised, to open a sentence.</summary>
    internal static string Sentence(string verb) =>
        verb.Length == 0 ? verb : char.ToUpperInvariant(verb[0]) + verb[1..];
}
