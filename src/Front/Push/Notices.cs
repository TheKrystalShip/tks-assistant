using System.Globalization;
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
    public static string Ending(PermissionRepliedFrame replied)
    {
        var fromNotification = replied.Source == AnswerSources.Notification;
        return replied.Lapsed == true ? "Ended before you answered"
            : replied.Reply switch
            {
                PermissionReplies.Once => fromNotification ? "Allowed from the notification" : "Allowed",
                PermissionReplies.Always => "Always allowed",
                _ => fromNotification ? "Rejected from the notification" : "Rejected",
            };
    }

    /// <summary>
    /// What a button carries: the agent, the turn and the ask, which are all the front needs to answer it, since it keeps no
    /// record of the asks it told.
    /// </summary>
    public static string Argument(string agent, string turnId, string requestId) => $"{agent}|{turnId}|{requestId}";

    /// <summary>Reads what <see cref="Argument"/> wrote; null for any other text.</summary>
    public static (string Agent, string TurnId, string RequestId)? ParseArgument(string argument) =>
        argument.Split('|') is [{ Length: > 0 } agent, { Length: > 0 } turnId, { Length: > 0 } requestId] ? (agent, turnId, requestId) : null;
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
/// What a reminder of a memory entry reads as in the person's notifications: the evening before the entry's day, its one line,
/// with the day in words; the notification opens the entry, and Done with it ends the entry today.
/// </summary>
internal static class ReminderNotice
{
    /// <summary>The button that ends the entry today: the person is done with what it was about.</summary>
    public const string EndButton = "end";

    public static readonly NotificationKind Kind = new("reminder", "Reminders of what you kept", "calendar", "teal")
    {
        Description = "The evening before the day of something you kept: a booking, a ticket, an appointment.",
    };

    /// <summary>The key of the row about a reminder: a person is told about one reminder once.</summary>
    public static string Key(string noticeId) => "reminder:" + noticeId;

    /// <summary>The one line on a locked phone: the entry, as what comes tomorrow.</summary>
    public static string Text(MemoryReminder reminder) => "Tomorrow: " + reminder.Summary.TrimEnd('.');

    /// <summary>The entry's day in words, or as written when it does not read as a day.</summary>
    public static string Detail(MemoryReminder reminder) =>
        DateOnly.TryParseExact(reminder.Day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
            ? day.ToString("dddd d MMMM", CultureInfo.InvariantCulture)
            : reminder.Day;

    /// <summary>What the button carries: the agent and the entry, all the front needs to end it.</summary>
    public static string Argument(string agent, string key) => agent + "|" + key;

    /// <summary>Reads what <see cref="Argument"/> wrote; null for any other text.</summary>
    public static (string Agent, string Key)? ParseArgument(string argument) =>
        argument.Split('|', 2) is [{ Length: > 0 } agent, { Length: > 0 } key] ? (agent, key) : null;
}

/// <summary>
/// Tells a person about a waiting ask, a finished turn or a reminder, and rewrites an ask's row as it settles. Telling answers whether the
/// library took the row, so the harness is told only of what was told; settling is best effort: the ask is answered or ends
/// with its turn whether or not the notification hears of it.
/// </summary>
internal sealed class Notices(INotifier notifier, IOptions<FrontOptions> options, ILogger<Notices> logger)
{
    private static JsonObject DataOf(string agent, string conversationId) =>
        new() { ["agent"] = agent, ["conversationId"] = conversationId };

    /// <summary>Whether the front keeps notifications at all: it has a directory for them and push is not switched off.</summary>
    public bool Active => options.Value.Push.Enabled && !string.IsNullOrWhiteSpace(options.Value.DataDirectory);

    /// <summary>Records the ask for its owner and pushes it to their devices. True once the library has answered.</summary>
    public async Task<bool> TellAskAsync(Notice notice, CancellationToken ct)
    {
        if (notice.Request is not { } request)
            return false;

        try
        {
            var site = options.Value.Agents[notice.Agent];
            await notifier.TellAsync(
                notice.Subject,
                new NotificationDraft
                {
                    Kind = AskNotice.Kind.Id,
                    Key = AskNotice.Key(request.RequestId),
                    Text = AskNotice.Title(request),
                    Detail = AskNotice.Detail(request),
                    Data = DataOf(notice.Agent, notice.ConversationId),
                    Url = site.ConversationUrl(notice.ConversationId),
                    Buttons = ButtonsOf(notice, request),
                },
                ct);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not record a waiting ask of {Tool}", request.Tool);
            return false;
        }
    }

    /// <summary>Deletes everything told to a person of an agent, or of one conversation with it. Their devices stay registered.</summary>
    public void Forget(string agent, string subject, string? conversationId = null)
    {
        if (Active)
            notifier.ForgetAbout(subject, conversationId is null
                ? new Dictionary<string, string> { ["agent"] = agent }
                : new Dictionary<string, string> { ["agent"] = agent, ["conversationId"] = conversationId });
    }

    // Reject is always offered. Allow once is offered only for an ask a notification's button may allow.
    private static NotificationButton[] ButtonsOf(Notice notice, PermissionRequest request)
    {
        var argument = AskNotice.Argument(notice.Agent, notice.TurnId, request.RequestId);
        var reject = new NotificationButton("Reject", AskNotice.RejectButton, argument, DateTimeOffset.MaxValue);
        return request.Notification
            ? [new NotificationButton("Allow once", AskNotice.OnceButton, argument, DateTimeOffset.MaxValue), reject]
            : [reject];
    }

    /// <summary>
    /// States how an ask ended. Only the row is rewritten, and only when one was told: the library answers nothing for an
    /// ask it holds no row of, and nothing is pushed.
    /// </summary>
    public async Task SettledAsync(string subject, PermissionRepliedFrame replied)
    {
        try
        {
            await notifier.UpdateAsync(
                subject, AskNotice.Key(replied.RequestId),
                new NotificationChange { Detail = AskNotice.Ending(replied), Push = false }, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not record how an ask {Request} ended", replied.RequestId);
        }
    }

    /// <summary>Tells a person of a memory entry whose day is tomorrow. True once the library has answered.</summary>
    public async Task<bool> TellReminderAsync(Notice notice, CancellationToken ct)
    {
        if (notice.Reminder is not { } reminder)
            return false;

        try
        {
            var site = options.Value.Agents[notice.Agent];
            await notifier.TellAsync(
                notice.Subject,
                new NotificationDraft
                {
                    Kind = ReminderNotice.Kind.Id,
                    Key = ReminderNotice.Key(notice.Id),
                    Text = ReminderNotice.Text(reminder),
                    Detail = ReminderNotice.Detail(reminder),
                    Data = new() { ["agent"] = notice.Agent },
                    Url = site.MemoryUrl(reminder.Key),
                    Buttons =
                    [
                        new NotificationButton(
                            "Done with it", ReminderNotice.EndButton, ReminderNotice.Argument(notice.Agent, reminder.Key), DateTimeOffset.MaxValue),
                    ],
                },
                ct);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not tell a reminder of {Key}", reminder.Key);
            return false;
        }
    }

    /// <summary>Tells a person a turn of theirs ended while they were away. True once the library has answered.</summary>
    public async Task<bool> TellTurnEndedAsync(string agent, string subject, string conversationId, string turnId, TurnOutcome outcome)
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
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not tell how turn {Turn} ended", turnId);
            return false;
        }
    }
}

/// <summary>How a finished turn came out, as its stream says: the reply, or why it stopped.</summary>
internal sealed record TurnOutcome(string? Reply, string? Failure);
