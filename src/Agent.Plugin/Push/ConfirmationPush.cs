using System.Text.Json;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.WebPush;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>
/// What a waiting proposal reads as on a lock screen, and the payloads that carry it. The verb and the
/// subject are the plugin's, the same words every surface names the action by: a notification that calls
/// it something the chat does not is, to its reader, about a different action.
/// </summary>
internal static class ConfirmationNotice
{
    /// <summary>The one line that has to make sense on a locked phone: the operation and its subject.</summary>
    public static string Title(string verb, string subject) => $"{Sentence(verb)} {subject}?";

    /// <summary>
    /// What is being asked, and by when. The deadline is stated because it is short and real: a
    /// notification that hides it is one somebody reads at leisure and acts on too late.
    /// </summary>
    public static string Body(DateTimeOffset expiresAt, DateTimeOffset now)
    {
        var left = expiresAt - now;
        if (left <= TimeSpan.Zero)
            return "This has expired.";

        var minutes = (int)Math.Ceiling(left.TotalMinutes);
        var window = minutes <= 1 ? "under a minute" : $"about {minutes} minutes";
        return $"The assistant staged this and is waiting on you — you have {window} to decide.";
    }

    /// <summary>
    /// The body the service worker parses. Never the action's contents: a notification is delivered
    /// through a push service and rendered by an OS, and nothing a plugin holds belongs in either. The
    /// tag names the proposal so a second notification about it replaces the first.
    /// </summary>
    public static byte[] Payload(
        HeldAction action, string confirmHandle, string cancelHandle, string tagPrefix, DateTimeOffset now) =>
        JsonSerializer.SerializeToUtf8Bytes(
            new ConfirmationNoticeWire
            {
                Title = Title(action.Verb, action.Subject),
                Body = Body(action.ExpiresAt, now),
                ExpiresAt = action.ExpiresAt.ToString("O"),
                Tag = tagPrefix + ":" + action.Handle,
                Confirm = confirmHandle,
                Cancel = cancelHandle,
            },
            BrowserWireJsonContext.Default.ConfirmationNoticeWire);

    /// <summary>
    /// How a proposal confirmed from a notification ended. It carries no handles, which is what the
    /// service worker draws it without buttons by, and its tag is the question's, so the answer replaces
    /// the question on the shade.
    /// </summary>
    public static byte[] OutcomePayload(string title, string body, string handle, string tagPrefix) =>
        JsonSerializer.SerializeToUtf8Bytes(
            new OutcomeNoticeWire { Title = title, Body = body, Tag = tagPrefix + ":" + handle },
            BrowserWireJsonContext.Default.OutcomeNoticeWire);

    /// <summary><paramref name="verb"/> with its first letter raised, to open a sentence.</summary>
    public static string Sentence(string verb) =>
        verb.Length == 0 ? verb : char.ToUpperInvariant(verb[0]) + verb[1..];
}

/// <summary>
/// Announces a waiting proposal to the phone of the person it is waiting on, once they have stopped
/// looking at it.
/// </summary>
/// <remarks>
/// <para>
/// <b>The trigger is presence, not a delay.</b> The plugin knows whether a person has a stream open
/// (<see cref="PluginPresence"/>), and every stream shows a proposal inline. A proposal whose person is
/// present is left exactly as it was and examined again on the next pass: somebody at their desk when it
/// was staged may walk away with three minutes still on the clock, which is the case this exists for.
/// </para>
/// <para>
/// <b>It announces, it does not decide.</b> The buttons carry handles; the tap runs the action as the
/// person who staged it, and the action checks what that person may still do.
/// </para>
/// </remarks>
internal sealed class ConfirmationPushWorker(
    ConfirmationBook book,
    PushStores stores,
    PushTaps taps,
    PluginPresence presence,
    WebPushSender sender,
    IOptions<AssistantPluginOptions> options,
    TimeProvider clock,
    ILogger<ConfirmationPushWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var push = options.Value.Push;
        if (!stores.Available)
        {
            logger.LogInformation("Confirmation push is off; waiting proposals are announced nowhere.");
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(push.PollSeconds, 1)), clock);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!await timer.WaitForNextTickAsync(stoppingToken))
                    return;

                await SweepAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // One bad pass must not end the loop: everything it looks at is short-lived, so a worker
                // that stops means silence from here on rather than one missed notification.
                logger.LogError(ex, "Confirmation push pass failed; retrying on the next tick");
            }
        }
    }

    /// <summary>One pass over everything waiting. Public so a test can drive it against a clock.</summary>
    public async Task SweepAsync(CancellationToken ct)
    {
        if (!stores.Available)
            return;

        var push = options.Value.Push;
        var grace = TimeSpan.FromSeconds(Math.Max(push.PresenceGraceSeconds, 0));
        foreach (var waiting in book.Unannounced())
        {
            if (ct.IsCancellationRequested)
                return;

            if (presence.PresentWithin(waiting.Owner, grace))
                continue;

            var devices = stores.For(waiting.Owner);
            if (devices.Count == 0)
                continue;

            if (await AnnounceAsync(waiting, devices, ct))
                book.MarkAnnounced(waiting.Handle);
        }
    }

    // Whether any device accepted it. False leaves the proposal unannounced, so a push service having a
    // bad minute costs a retry rather than the notification.
    private async Task<bool> AnnounceAsync(HeldAction waiting, IReadOnlyList<StoredSubscription> devices, CancellationToken ct)
    {
        var push = options.Value.Push;
        var keys = stores.Keys();
        var delivered = false;
        foreach (var device in devices)
        {
            // A handle per device per button. Sharing one pair would mean retiring a browser voids the
            // buttons on another, and "which device acted" would have no answer.
            var endpoint = device.Subscription.Endpoint;
            var confirm = taps.Mint(TapVerb.Confirm, waiting.Handle, endpoint, waiting.ExpiresAt);
            var cancel = taps.Mint(TapVerb.Cancel, waiting.Handle, endpoint, waiting.ExpiresAt);
            var payload = ConfirmationNotice.Payload(waiting, confirm, cancel, push.NotificationTag, clock.GetUtcNow());
            var result = await sender.SendAsync(device.Subscription, payload, keys, push.Subject, ct);
            switch (result.Outcome)
            {
                case PushOutcome.Accepted:
                    // Accepted by the push service is not shown on a phone, and this says only the first.
                    delivered = true;
                    logger.LogDebug("Handed a waiting {Verb} to the push service", waiting.Verb);
                    break;
                case PushOutcome.Expired:
                    logger.LogInformation("Retiring a push subscription: {Reason}", result.Error);
                    stores.Retire(endpoint);
                    taps.VoidForEndpoint(endpoint);
                    break;
                default:
                    logger.LogWarning(
                        "Could not announce a waiting {Verb} to a device ({Status}): {Error}", waiting.Verb, result.Status, result.Error);
                    break;
            }
        }

        return delivered;
    }
}

/// <summary>
/// Redeems a notification's button. The handle is the whole credential: a service worker wakes on an OS
/// push with no page, no bearer and nothing it could sign with.
/// </summary>
/// <remarks>
/// A confirmed action runs detached from the request, because a service worker is terminated long before
/// a slow action finishes; what the answer claims is only what is known at the tap, that it was approved
/// and started. The outcome comes back the way the question went out, as a second push to the device that
/// approved it.
/// </remarks>
internal sealed class PushTapRunner(
    ConfirmationBook book,
    ConfirmationService confirmations,
    PushStores stores,
    PushTaps taps,
    WebPushSender sender,
    IOptions<AssistantPluginOptions> options,
    ILogger<PushTapRunner> logger)
{
    public const string Invalid = "That notification is no longer valid.";
    public const string Handled = "That action has already been handled or has expired.";

    /// <summary>Redeems <paramref name="handle"/>. Always an answer, never an error status: the caller is a service worker with no user in front of it.</summary>
    public async Task<PushActionWire> TapAsync(string handle)
    {
        if (!taps.TryTake(handle, out var tap))
            return new PushActionWire(false, Invalid);

        if (book.Peek(tap.ActionHandle) is not { } peeked)
            return new PushActionWire(false, Handled);

        if (tap.Verb == TapVerb.Confirm && !peeked.RunsFromNotification)
            return new PushActionWire(false, $"The {peeked.Verb} cannot be confirmed from a notification; open the assistant to confirm it there.");

        // The tap names the person: it was minted for the one the proposal belongs to.
        switch (book.Claim(tap.ActionHandle, peeked.Owner, out var action))
        {
            case ClaimOutcome.Claimed:
                break;
            case ClaimOutcome.Expired:
                await confirmations.ExpireAsync(action!);
                return new PushActionWire(false, Handled);
            default:
                return new PushActionWire(false, Handled);
        }

        if (tap.Verb == TapVerb.Cancel)
        {
            await confirmations.DeclineAsync(action!);
            return new PushActionWire(true, "Cancelled.");
        }

        _ = Task.Run(() => RunAsync(action!, tap), CancellationToken.None);
        return new PushActionWire(true, $"Confirmed — running the {action!.Verb} now. I'll let you know how it goes.");
    }

    private async Task RunAsync(HeldAction action, TapAction tap)
    {
        var outcome = await confirmations.ConfirmAsync(action, action.Stager, fromNotification: true, progress: null);
        var title = outcome.Status == ConfirmationStatuses.Confirmed
            ? $"{ConfirmationNotice.Sentence(action.Verb)} {action.Target} — done"
            : $"Couldn't {action.Verb} {action.Target}";
        await NotifyAsync(action, tap.Endpoint, title, outcome.Result.Text);
    }

    // Only the device that approved it: the others were never told the question, so an answer would
    // arrive at them with nothing to be an answer to.
    private async Task NotifyAsync(HeldAction action, string endpoint, string title, string body)
    {
        var device = stores.For(action.Owner).FirstOrDefault(d => string.Equals(d.Subscription.Endpoint, endpoint, StringComparison.Ordinal));
        if (device is null)
        {
            // Unsubscribed between approving and finishing. The action still ran; inventing a delivery would be worse than the silence.
            logger.LogInformation("No device left to report a confirmed {Verb} to", action.Verb);
            return;
        }

        var push = options.Value.Push;
        try
        {
            var result = await sender.SendAsync(
                device.Subscription, ConfirmationNotice.OutcomePayload(title, body, action.Handle, push.NotificationTag),
                stores.Keys(), push.Subject, CancellationToken.None);
            if (result.Outcome == PushOutcome.Expired)
            {
                stores.Retire(endpoint);
                taps.VoidForEndpoint(endpoint);
            }
            else if (result.Outcome == PushOutcome.Failed)
            {
                logger.LogWarning("Could not report a confirmed {Verb} ({Status}): {Error}", action.Verb, result.Status, result.Error);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not report a confirmed {Verb}", action.Verb);
        }
    }
}
