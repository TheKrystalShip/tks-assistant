using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.WebPush;

namespace TheKrystalShip.Agent.Service.Push;

/// <summary>
/// Runs an action approved from a notification, and sends the verdict back to the device that
/// approved it.
/// </summary>
/// <remarks>
/// <para>
/// <b>Detached, because the caller cannot wait.</b> An approved action runs to completion, which can be
/// minutes. The redemption route is called by a service worker woken by a push: browsers give one a
/// short, unstated budget and terminate it, so a request held open for the length of the action returns
/// to nothing at all. The person taps Confirm, sees no answer, and reasonably concludes it did not work
/// — while it runs.
/// </para>
/// <para>
/// A notification has no stream, so the verdict comes back the way the question went out: as a second
/// push, to the same device. Nothing is claimed before it is known — the immediate answer says the
/// action was approved and started, which is true, and the outcome says what happened when there is an
/// outcome to state.
/// </para>
/// <para>
/// Everything here runs OUTSIDE the request: its own DI scope, and the application's lifetime token
/// rather than the request's, which is cancelled as soon as the response completes.
/// </para>
/// </remarks>
public sealed class PushConfirmationRunner<TAction>(
    IServiceScopeFactory scopes,
    IConfirmationPushHost<TAction> host,
    IPushSubscriptionStore subscriptions,
    WebPushSender sender,
    IOptions<AssistantPushOptions> options,
    IHostApplicationLifetime lifetime,
    ILogger<PushConfirmationRunner<TAction>> logger)
{
    /// <summary>
    /// Start <paramref name="action"/> on behalf of <paramref name="approver"/>, who approved it from
    /// <paramref name="pushed"/>'s device, and notify that device when it settles.
    /// </summary>
    public void Start(TAction action, PushAction pushed, AssistantCaller approver)
    {
        _ = Task.Run(() => RunAsync(action, pushed, approver), CancellationToken.None);
    }

    private async Task RunAsync(TAction action, PushAction pushed, AssistantCaller approver)
    {
        var ct = lifetime.ApplicationStopping;
        var words = host.Describe(action);
        var verb = words.Verb;

        string title;
        string body;
        try
        {
            using var scope = scopes.CreateScope();
            var outcome = await host
                .ExecuteAsync(action, approver, pushed.Stager, scope.ServiceProvider, ct)
                .ConfigureAwait(false);

            title = outcome.Ok
                ? $"{ConfirmationNotice.Sentence(verb)} {words.Target} — done"
                : $"Couldn't {verb} {words.Target}";
            body = outcome.Summary;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The host is shutting down mid-action. Say that rather than reporting a failure: the
            // action may well have completed, and there is no longer any way to find out.
            title = $"Couldn't confirm the {verb}";
            body = options.Value.InterruptedMessage;
            logger.LogWarning("Shutdown interrupted a {Verb} confirmed from a notification.", verb);
        }
        catch (Exception ex)
        {
            title = $"Couldn't {verb} {words.Target}";
            body = "The action failed. Open the assistant for the detail.";
            logger.LogError(ex, "A {Verb} confirmed from a notification failed.", verb);
        }

        await NotifyAsync(pushed, title, body, ct).ConfigureAwait(false);
    }

    /// <summary>Send the verdict to the one device that approved it.</summary>
    /// <remarks>
    /// Only that device, not every device the person owns: the others were never told the question, so
    /// an answer would arrive at them with nothing to be an answer to.
    /// </remarks>
    private async Task NotifyAsync(PushAction pushed, string title, string body, CancellationToken ct)
    {
        var device = subscriptions.For(pushed.Stager.UserId)
            .FirstOrDefault(d => string.Equals(
                d.Subscription.Endpoint, pushed.Endpoint, StringComparison.Ordinal));

        if (device is null)
        {
            // Unsubscribed between approving and finishing. The action still ran; there is simply
            // nowhere to say so, and inventing a delivery would be worse than the silence.
            logger.LogInformation(
                "No device left to report a confirmed action to for {User}.", pushed.Stager.UserId);
            return;
        }

        var push = options.Value;
        var payload = ConfirmationNotice.OutcomePayload(title, body, pushed.ConfirmationHandle, push.NotificationTag);
        var result = await sender
            .SendAsync(device.Subscription, payload, subscriptions.Keys(), push.Subject, ct)
            .ConfigureAwait(false);

        if (result.Outcome == PushOutcome.Expired)
            subscriptions.Retire(pushed.Endpoint);
        else if (result.Outcome == PushOutcome.Failed)
            logger.LogWarning(
                "Could not report a confirmed action to {User} ({Status}): {Error}",
                pushed.Stager.UserId, result.Status, result.Error);
    }
}
