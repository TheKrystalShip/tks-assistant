using System.Text.Json.Nodes;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Notifications;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>
/// What a waiting proposal reads as in a person's notifications. The verb and the subject are the
/// plugin's, the same words every surface names the action by: a notification that calls it something
/// the chat does not is, to its reader, about a different action.
/// </summary>
internal static class ProposalNotice
{
    /// <summary>The title every push carries.</summary>
    public const string PushTitle = "The assistant";

    public const string ConfirmButton = "confirm";
    public const string CancelButton = "cancel";

    /// <summary>The one kind the plugin tells: a staged action waiting on a person who has left every surface.</summary>
    public static readonly NotificationKind Kind = new("proposal", "Actions waiting on you", "circle-help", "teal")
    {
        Description = "A proposal the assistant staged that is waiting for your decision while you are away.",
    };

    /// <summary>The key of the row about a proposal: a person is told about one proposal once.</summary>
    public static string Key(string handle) => "proposal:" + handle;

    /// <summary>The one line that has to make sense on a locked phone: the operation and its subject.</summary>
    public static string Title(string verb, string subject) => $"{Sentence(verb)} {subject}?";

    /// <summary>
    /// What is being asked, and by when. The deadline is stated because it is short and real: a
    /// notification that hides it is one somebody reads at leisure and acts on too late.
    /// </summary>
    public static string Detail(DateTimeOffset expiresAt, DateTimeOffset now)
    {
        var left = expiresAt - now;
        if (left <= TimeSpan.Zero)
            return "Waiting on you · expired";

        var minutes = (int)Math.Ceiling(left.TotalMinutes);
        var window = minutes <= 1 ? "under a minute" : $"about {minutes} minutes";
        return $"Waiting on you · {window} left to decide";
    }

    /// <summary>How a settled proposal ended, in plain words; null for a status that is not an ending.</summary>
    public static string? Ending(string status, string? result, bool fromNotification)
    {
        var text = string.IsNullOrWhiteSpace(result) ? null : " · " + result.Trim();
        return status switch
        {
            ConfirmationStatuses.Confirmed => (fromNotification ? "Confirmed from the notification" : "Confirmed") + text,
            ConfirmationStatuses.Failed => "Failed" + text,
            ConfirmationStatuses.Declined => "Declined",
            ConfirmationStatuses.Expired => "Expired before you answered",
            _ => null,
        };
    }

    /// <summary><paramref name="verb"/> with its first letter raised, to open a sentence.</summary>
    public static string Sentence(string verb) =>
        verb.Length == 0 ? verb : char.ToUpperInvariant(verb[0]) + verb[1..];
}

/// <summary>
/// Tells a person about a waiting proposal, and rewrites that row as the proposal settles. Both are
/// best effort: the action has run or been refused whether or not the notification hears of it.
/// </summary>
internal sealed class ProposalNotifier(
    INotifier notifier, IOptions<AssistantPluginOptions> options, TimeProvider clock, ILogger<ProposalNotifier> logger)
{
    /// <summary>Whether the plugin keeps notifications at all: it has a directory for them and push is not switched off.</summary>
    public bool Active =>
        options.Value.Push.Enabled && !string.IsNullOrWhiteSpace(options.Value.DataDirectory);

    /// <summary>Records the proposal for its owner and pushes it to their devices. True once the library has answered.</summary>
    public async Task<bool> TellAsync(HeldAction waiting, CancellationToken ct)
    {
        try
        {
            // A button per verb; the library mints a handle per device, voids the other on the first tap
            // and refuses both after the proposal's own expiry.
            await notifier.TellAsync(
                waiting.Owner,
                new NotificationDraft
                {
                    Kind = ProposalNotice.Kind.Id,
                    Key = ProposalNotice.Key(waiting.Handle),
                    Text = ProposalNotice.Title(waiting.Verb, waiting.Subject),
                    Detail = ProposalNotice.Detail(waiting.ExpiresAt, clock.GetUtcNow()),
                    Data = new JsonObject { ["conversationId"] = waiting.ConversationId },
                    Buttons =
                    [
                        new NotificationButton("Confirm", ProposalNotice.ConfirmButton, waiting.Handle, waiting.ExpiresAt),
                        new NotificationButton("Cancel", ProposalNotice.CancelButton, waiting.Handle, waiting.ExpiresAt),
                    ],
                },
                ct);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not record a waiting {Verb}", waiting.Verb);
            return false;
        }
    }

    /// <summary>
    /// States how a proposal that was told ended. Only the outcome of one confirmed from the notification
    /// is pushed: it replaces the question on the shade. Every other ending only rewrites the row.
    /// </summary>
    public async Task SettledAsync(HeldAction action, string status, string? result, bool fromNotification)
    {
        if (!action.Announced || ProposalNotice.Ending(status, result, fromNotification) is not { } ending)
            return;

        var push = fromNotification && status is ConfirmationStatuses.Confirmed or ConfirmationStatuses.Failed;
        try
        {
            await notifier.UpdateAsync(
                action.Owner, ProposalNotice.Key(action.Handle),
                new NotificationChange { Detail = ending, Push = push }, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not record how a {Verb} ended", action.Verb);
        }
    }
}

/// <summary>
/// Records a waiting proposal for the person it is waiting on, once they have stopped looking at it.
/// </summary>
/// <remarks>
/// <para>
/// <b>The trigger is presence, not a delay.</b> The plugin knows whether a person has a stream open
/// (<see cref="PluginPresence"/>), and every stream shows a proposal inline. A proposal whose person is
/// present is left exactly as it was and examined again on the next pass: somebody at their desk when it
/// was staged may walk away with three minutes still on the clock, which is the case this exists for.
/// </para>
/// <para>
/// <b>It records whether or not the person has a device.</b> The row is the person's history; the library
/// pushes it to whichever devices they have.
/// </para>
/// <para>
/// <b>It tells, it does not decide.</b> The buttons carry handles; the tap runs the action as the person
/// who staged it, and the action checks what that person may still do.
/// </para>
/// </remarks>
internal sealed class ConfirmationPushWorker(
    ConfirmationBook book,
    ProposalNotifier proposals,
    PluginPresence presence,
    IOptions<AssistantPluginOptions> options,
    TimeProvider clock,
    ILogger<ConfirmationPushWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var push = options.Value.Push;
        if (!proposals.Active)
        {
            logger.LogInformation("Notifications are off; waiting proposals are recorded nowhere.");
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
                logger.LogError(ex, "Proposal notification pass failed; retrying on the next tick");
            }
        }
    }

    /// <summary>One pass over everything waiting. Public so a test can drive it against a clock.</summary>
    public async Task SweepAsync(CancellationToken ct)
    {
        if (!proposals.Active)
            return;

        var grace = TimeSpan.FromSeconds(Math.Max(options.Value.Push.PresenceGraceSeconds, 0));
        foreach (var waiting in book.Unannounced())
        {
            if (ct.IsCancellationRequested)
                return;

            if (presence.PresentWithin(waiting.Owner, grace))
                continue;

            if (await proposals.TellAsync(waiting, ct))
                book.MarkAnnounced(waiting.Handle);
        }
    }
}

/// <summary>
/// Redeems a notification's buttons. The library has verified the handle and voided it and its sibling;
/// the person it was minted for is the one the proposal belongs to.
/// </summary>
/// <remarks>
/// A confirmed action runs detached from the request, because a service worker is terminated long before
/// a slow action finishes; what the answer claims is only what is known at the tap, that it was approved
/// and started. The outcome then rewrites the proposal's row and is pushed to the person's devices.
/// </remarks>
internal sealed class ProposalActions(ConfirmationBook book, ConfirmationService confirmations) : INotificationActionHandler
{
    public const string Handled = "That action has already been handled or has expired.";

    public async Task<(bool Ok, string Message)> RedeemAsync(string person, string name, string argument, CancellationToken ct)
    {
        if (book.Peek(argument) is not { } peeked)
            return (false, Handled);

        var confirm = name == ProposalNotice.ConfirmButton;
        if (!confirm && name != ProposalNotice.CancelButton)
            return (false, Handled);

        if (confirm && !peeked.RunsFromNotification)
            return (false, $"The {peeked.Verb} cannot be confirmed from a notification; open the assistant to confirm it there.");

        switch (book.Claim(argument, person, out var action))
        {
            case ClaimOutcome.Claimed:
                break;
            case ClaimOutcome.Expired:
                await confirmations.ExpireAsync(action!);
                return (false, Handled);
            default:
                return (false, Handled);
        }

        if (!confirm)
        {
            await confirmations.DeclineAsync(action!);
            return (true, "Cancelled.");
        }

        _ = Task.Run(
            () => confirmations.ConfirmAsync(action!, action!.Stager, fromNotification: true, progress: null),
            CancellationToken.None);
        return (true, $"Confirmed — running the {action!.Verb} now. I'll let you know how it goes.");
    }
}
