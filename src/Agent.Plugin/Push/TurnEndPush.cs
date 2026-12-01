using System.Text.Json.Nodes;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Notifications;

namespace TheKrystalShip.Agent.Plugin;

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
/// Tells a person that a turn of theirs ended while no surface of theirs was open: what it answered, or that it
/// stopped. A turn they stopped themselves, or one they watched end, tells nothing. Best effort, as an ask's notice is.
/// </summary>
internal sealed class TurnEndNotifier(
    INotifier notifier, PluginPresence presence, AskNotifier asks, IOptions<AssistantPluginOptions> options,
    ILogger<TurnEndNotifier> logger)
{
    public async Task EndedAsync(ActiveTurn turn)
    {
        if (!asks.Active || turn.TurnId.Length == 0)
            return;
        if (turn.Final is null && turn.Failure is null or { Code: "cancelled" })
            return;
        var grace = TimeSpan.FromSeconds(Math.Max(options.Value.Push.PresenceGraceSeconds, 0));
        if (presence.PresentWithin(turn.Person.Subject, grace))
            return;

        var (text, detail) = turn.Final is { } final && !string.IsNullOrWhiteSpace(final.Text)
            ? (TurnEndNotice.Text(final.Text), "Done while you were away")
            : ("The assistant stopped before it finished", turn.Failure?.Message ?? "It ended without a reply");
        try
        {
            await notifier.TellAsync(
                turn.Person.Subject,
                new NotificationDraft
                {
                    Kind = TurnEndNotice.Kind.Id,
                    Key = TurnEndNotice.Key(turn.TurnId),
                    Text = text,
                    Detail = detail,
                    Data = new JsonObject { ["conversationId"] = turn.ConversationId },
                    Url = options.Value.Push.ConversationUrl(turn.ConversationId),
                },
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not tell how turn {Turn} ended", turn.TurnId);
        }
    }
}
