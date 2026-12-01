using System.Text.Json.Nodes;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Notifications;

namespace TheKrystalShip.Assistant.Front.Push;

/// <summary>
/// What an ask waiting on a person reads as in their notifications. Its title is the one the tool gave the ask, the same
/// words the chat shows it with: a notification that calls it something else is, to its reader, about a different action.
/// </summary>
internal static class AskNotice
{
    /// <summary>The title every push carries.</summary>
    public const string PushTitle = "The assistant";

    public const string OnceButton = PermissionReplies.Once;
    public const string RejectButton = PermissionReplies.Reject;

    /// <summary>The kind that tells an ask waiting on a person who has left every surface.</summary>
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

/// <summary>What a turn that ended while its person was away reads as in their notifications.</summary>
internal static class TurnEndNotice
{
    /// <summary>The longest a reply's first line is shown before it is cut.</summary>
    public const int TextLimit = 140;

    public static readonly NotificationKind Kind = new("finished", "Work done while you were away", "circle-check", "teal")
    {
        Description = "The assistant finished something you left it working on, or stopped before it could.",
    };

    /// <summary>The key of the row about a turn: a person is told about one turn once.</summary>
    public static string Key(string turnId) => "turn:" + turnId;

    /// <summary>The reply's first line, cut at a word to fit a locked phone's line.</summary>
    public static string Text(string reply)
    {
        var line = reply.Trim().Split('\n', 2)[0].Trim();
        if (line.Length <= TextLimit)
            return line;
        var cut = line.LastIndexOf(' ', TextLimit - 1);
        return line[..(cut > 0 ? cut : TextLimit - 1)].TrimEnd(',', ';', ':', ' ') + "…";
    }
}

/// <summary>
/// Tells a person about a waiting ask, a finished turn, and rewrites an ask's row as it settles. All of it is best effort:
/// the ask is answered or ends with its turn whether or not the notification hears of it.
/// </summary>
internal sealed class Notices(INotifier notifier, IOptions<FrontOptions> options, ILogger<Notices> logger)
{
    private static JsonObject DataOf(string agent, string conversationId) =>
        new() { ["agent"] = agent, ["conversationId"] = conversationId };

    /// <summary>Whether the front keeps notifications at all: it has a directory for them and push is not switched off.</summary>
    public bool Active => options.Value.Push.Enabled && !string.IsNullOrWhiteSpace(options.Value.DataDirectory);

    /// <summary>Records the ask for its owner and pushes it to their devices. True once the library has answered.</summary>
    public async Task<bool> TellAskAsync(AskEntry waiting, CancellationToken ct)
    {
        try
        {
            var site = options.Value.Agents[waiting.Agent];
            await notifier.TellAsync(
                waiting.Subject,
                new NotificationDraft
                {
                    Kind = AskNotice.Kind.Id,
                    Key = AskNotice.Key(waiting.Request.RequestId),
                    Text = AskNotice.Title(waiting.Request),
                    Detail = AskNotice.Detail(waiting.Request),
                    Data = DataOf(waiting.Agent, waiting.ConversationId),
                    Url = site.ConversationUrl(waiting.ConversationId),
                    Buttons = ButtonsOf(waiting.Request),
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

    // Reject is always offered. Allow once is offered only for an ask a notification's button may allow.
    private static NotificationButton[] ButtonsOf(PermissionRequest request)
    {
        var reject = new NotificationButton("Reject", AskNotice.RejectButton, request.RequestId, DateTimeOffset.MaxValue);
        return request.Notification
            ? [new NotificationButton("Allow once", AskNotice.OnceButton, request.RequestId, DateTimeOffset.MaxValue), reject]
            : [reject];
    }

    /// <summary>States how an ask that was told ended. Only the row is rewritten; nothing is pushed.</summary>
    public async Task SettledAsync(AskEntry entry)
    {
        if (!entry.Announced)
            return;

        try
        {
            await notifier.UpdateAsync(
                entry.Subject, AskNotice.Key(entry.Request.RequestId),
                new NotificationChange { Detail = AskNotice.Ending(entry), Push = false }, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not record how an ask of {Tool} ended", entry.Request.Tool);
        }
    }

    /// <summary>Tells a person a turn of theirs ended while they were away.</summary>
    public async Task TellTurnEndedAsync(string agent, string subject, string conversationId, string turnId, TurnOutcome outcome)
    {
        var (text, detail) = outcome.Reply is { } reply && !string.IsNullOrWhiteSpace(reply)
            ? (TurnEndNotice.Text(reply), "Done while you were away")
            : outcome.Failure is { } failure
                ? ("The assistant stopped before it finished", failure)
                : ("The assistant finished", "Done while you were away");
        try
        {
            await notifier.TellAsync(
                subject,
                new NotificationDraft
                {
                    Kind = TurnEndNotice.Kind.Id,
                    Key = TurnEndNotice.Key(turnId),
                    Text = text,
                    Detail = detail,
                    Data = DataOf(agent, conversationId),
                    Url = options.Value.Agents[agent].ConversationUrl(conversationId),
                },
                CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not tell how turn {Turn} ended", turnId);
        }
    }
}

/// <summary>How a finished turn came out, as its stream says: the reply, or why it stopped.</summary>
internal sealed record TurnOutcome(string? Reply, string? Failure);
