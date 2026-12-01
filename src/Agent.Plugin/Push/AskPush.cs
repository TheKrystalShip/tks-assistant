using System.Text.Json.Nodes;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Notifications;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>
/// What a waiting ask reads as in a person's notifications. Its title is the one the tool gave the ask, the
/// same words the chat shows it with: a notification that calls it something else is, to its reader, about a
/// different action.
/// </summary>
internal static class AskNotice
{
    /// <summary>The title every push carries.</summary>
    public const string PushTitle = "The assistant";

    public const string OnceButton = PermissionReplies.Once;
    public const string RejectButton = PermissionReplies.Reject;

    /// <summary>The one kind the plugin tells: an ask waiting on a person who has left every surface.</summary>
    public static readonly NotificationKind Kind = new("proposal", "Actions waiting on you", "circle-help", "teal")
    {
        Description = "An action the assistant asked to take, waiting for your answer while you are away.",
    };

    /// <summary>The key of the row about an ask: a person is told about one ask once.</summary>
    public static string Key(string requestId) => "permission:" + requestId;

    /// <summary>The one line that has to make sense on a locked phone: the action, as a question.</summary>
    public static string Title(PermissionRequest request) => $"{request.Title.TrimEnd('.', '?')}?";

    /// <summary>What is being asked.</summary>
    public static string Detail(PermissionRequest request) =>
        string.IsNullOrWhiteSpace(request.Summary) ? "Waiting on you" : $"Waiting on you · {request.Summary.Trim()}";

    /// <summary>How an ask ended, in plain words.</summary>
    public static string Ending(AskEntry entry) =>
        entry.Lapsed ? "Ended before you answered"
        : entry.Reply switch
        {
            PermissionReplies.Once => entry.FromNotification ? "Allowed from the notification" : "Allowed",
            PermissionReplies.Always => "Always allowed",
            _ => entry.FromNotification ? "Rejected from the notification" : "Rejected",
        };
}

/// <summary>
/// Tells a person about a waiting ask, and rewrites that row as the ask settles. Both are best effort: the
/// ask is answered or ends with its turn whether or not the notification hears of it.
/// </summary>
internal sealed class AskNotifier(
    INotifier notifier, IOptions<AssistantPluginOptions> options, ILogger<AskNotifier> logger)
{
    /// <summary>Whether the plugin keeps notifications at all: it has a directory for them and push is not switched off.</summary>
    public bool Active =>
        options.Value.Push.Enabled && !string.IsNullOrWhiteSpace(options.Value.DataDirectory);

    /// <summary>Records the ask for its owner and pushes it to their devices. True once the library has answered.</summary>
    public async Task<bool> TellAsync(AskEntry waiting, CancellationToken ct)
    {
        try
        {
            // A button per answer, when a button may answer it; the library mints a handle per device and voids
            // the other on the first tap. An ask has no expiry of its own: it ends with its turn.
            await notifier.TellAsync(
                waiting.Owner.Subject,
                new NotificationDraft
                {
                    Kind = AskNotice.Kind.Id,
                    Key = AskNotice.Key(waiting.Request.RequestId),
                    Text = AskNotice.Title(waiting.Request),
                    Detail = AskNotice.Detail(waiting.Request),
                    Data = new JsonObject { ["conversationId"] = waiting.ConversationId },
                    Url = options.Value.Push.ConversationUrl(waiting.ConversationId),
                    Buttons = waiting.Request.Notification
                        ?
                        [
                            new NotificationButton("Allow once", AskNotice.OnceButton, waiting.Request.RequestId, DateTimeOffset.MaxValue),
                            new NotificationButton("Reject", AskNotice.RejectButton, waiting.Request.RequestId, DateTimeOffset.MaxValue),
                        ]
                        : [],
                },
                ct);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not record a waiting ask of {Tool}", waiting.Request.Tool);
            return false;
        }
    }

    /// <summary>States how an ask that was told ended. Only the row is rewritten; nothing is pushed.</summary>
    public async Task SettledAsync(AskEntry entry)
    {
        if (!entry.Announced)
            return;

        try
        {
            await notifier.UpdateAsync(
                entry.Owner.Subject, AskNotice.Key(entry.Request.RequestId),
                new NotificationChange { Detail = AskNotice.Ending(entry), Push = false }, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not record how an ask of {Tool} ended", entry.Request.Tool);
        }
    }
}

/// <summary>Records a waiting ask for the person it waits on, once they have stopped looking at it.</summary>
/// <remarks>
/// <para>
/// <b>The trigger is presence, not a delay.</b> The plugin knows whether a person has a stream open
/// (<see cref="PluginPresence"/>), and every stream shows an ask inline. An ask whose person is present is left
/// as it is and examined again on the next pass, so somebody who walks away from one is told.
/// </para>
/// <para>
/// <b>It records whether or not the person has a device.</b> The row is the person's history; the library
/// pushes it to whichever devices they have.
/// </para>
/// </remarks>
internal sealed class AskPushWorker(
    PluginAsks asks,
    AskNotifier notifier,
    PluginPresence presence,
    IOptions<AssistantPluginOptions> options,
    TimeProvider clock,
    ILogger<AskPushWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var push = options.Value.Push;
        if (!notifier.Active)
        {
            logger.LogInformation("Notifications are off; waiting asks are recorded nowhere.");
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
                // One bad pass must not end the loop: a worker that stops means silence from here on.
                logger.LogError(ex, "Ask notification pass failed; retrying on the next tick");
            }
        }
    }

    /// <summary>One pass over everything waiting. Public so a test can drive it against a clock.</summary>
    public async Task SweepAsync(CancellationToken ct)
    {
        if (!notifier.Active)
            return;

        var grace = TimeSpan.FromSeconds(Math.Max(options.Value.Push.PresenceGraceSeconds, 0));
        foreach (var waiting in asks.Unannounced())
        {
            if (ct.IsCancellationRequested)
                return;

            if (presence.PresentWithin(waiting.Owner.Subject, grace))
                continue;

            if (await notifier.TellAsync(waiting, ct))
                asks.MarkAnnounced(waiting.Request.RequestId);
        }
    }
}

/// <summary>
/// Answers an ask from a notification's buttons. The library has verified the handle and voided it and its
/// sibling; the person it was minted for is the one the ask waits on. The call goes on as the turn's person,
/// since a button presents no session.
/// </summary>
internal sealed class AskActions(PluginAsks asks, HarnessClient harness, ILogger<AskActions> logger) : INotificationActionHandler
{
    public const string Handled = "That has already been answered, or its turn has ended.";

    public async Task<(bool Ok, string Message)> RedeemAsync(string person, string name, string argument, CancellationToken ct)
    {
        if (asks.Find(argument) is not { Reply: null } entry || name is not (AskNotice.OnceButton or AskNotice.RejectButton))
            return (false, Handled);

        if (name == AskNotice.OnceButton && !entry.Request.Notification)
            return (false, "This cannot be allowed from a notification; open the assistant to answer it there.");

        if (!asks.Answering(argument, entry.Owner with { }, fromNotification: true)
            || !string.Equals(entry.Owner.Subject, person, StringComparison.Ordinal))
            return (false, Handled);

        try
        {
            await harness.ReplyPermissionAsync(
                entry.Owner.Subject, entry.TurnId, argument, new PermissionReplyPost { Reply = name }, ct);
        }
        catch (HarnessException ex)
        {
            logger.LogInformation("A notification's answer to an ask was not taken: {Error}", ex.Error);
            return (false, Handled);
        }

        asks.Answered(argument, name);

        return name == AskNotice.OnceButton
            ? (true, "Allowed — the assistant goes on now.")
            : (true, "Rejected.");
    }
}
