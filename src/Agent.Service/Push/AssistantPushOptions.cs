namespace TheKrystalShip.Agent.Service.Push;

/// <summary>How confirmation notifications behave on this host.</summary>
public sealed class AssistantPushOptions
{
    /// <summary>
    /// Whether a waiting action may be announced at all. Inert until somebody subscribes a browser.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// The VAPID <c>sub</c> claim: a stable contact URI identifying who is sending, which is what a
    /// push service uses to reach an operator about a misbehaving sender. A <c>mailto:</c> or
    /// <c>https:</c> URI per RFC 8292 §2.1.
    /// </summary>
    public string Subject { get; set; } = "https://github.com/TheKrystalShip";

    /// <summary>
    /// How long after a person's last open surface closes they are still counted as present, and so
    /// still not worth notifying.
    /// </summary>
    public int PresenceGraceSeconds { get; set; } = 20;

    /// <summary>How often waiting actions are re-examined.</summary>
    public int PollSeconds { get; set; } = 5;

    /// <summary>
    /// The notification tag's prefix, followed by the action's handle, so a second notification about
    /// one action replaces the first on the shade rather than stacking under it.
    /// </summary>
    public string NotificationTag { get; set; } = "assistant-confirmation";

    /// <summary>
    /// The verdict's body when the host shut down while an approved action ran — the action may well
    /// have completed, and there is no longer any way to find out.
    /// </summary>
    public string InterruptedMessage { get; set; } =
        "The assistant restarted while this was running — check on it before retrying.";

    /// <summary>
    /// Why a notification's Confirm button cannot carry an action out on this host, or null where it can.
    /// </summary>
    /// <remarks>
    /// For a host whose actions run only with a credential the approving person presents, which a button
    /// woken on a locked phone does not carry. Set, Confirm answers this sentence and takes nothing, so
    /// the action keeps waiting where it was staged to be approved there; Cancel still works, because
    /// declining needs no credential.
    /// </remarks>
    public string? ConfirmUnavailable { get; set; }
}
