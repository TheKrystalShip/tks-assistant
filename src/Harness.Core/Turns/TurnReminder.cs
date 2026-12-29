using System.Globalization;
using System.Text;

using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Person;
using TheKrystalShip.Llm.Models;
using TheKrystalShip.Llm.Files;

namespace TheKrystalShip.Harness.Turns;

/// <summary>The turn a reminder is composed for.</summary>
/// <param name="Plugin">The plugin the turn belongs to.</param>
/// <param name="Request">The turn as the plugin opened it.</param>
/// <param name="Zone">The turn's time zone (<see cref="TurnZone"/>).</param>
/// <param name="KnowledgeAbove">
/// The sections of the agent's knowledge that stand beside an earlier message the conversation still replays: each key,
/// and when that message's turn began. They are not written out again.
/// </param>
/// <param name="Knowledge">How the agent's knowledge is placed beside the message, as its definition registered last gives it; null: as an agent that gives none.</param>
/// <param name="Memory">Whether the turn's profile has the person's memory; without it no saved entry is searched for the message.</param>
/// <param name="Conversation">
/// The turns the conversation replays before a message of the person's, oldest first, for a message that only makes sense after the one
/// before it; null on a turn the person did not start.
/// </param>
/// <param name="Ways">Whether the agent's memory says how things are done (<see cref="PluginProfile.LearnsAfter"/>): a line that bears on the message stands beside it though the memory block has it.</param>
public sealed record ReminderRequest(
    string Plugin, TurnRequest Request, TimeZoneInfo Zone, IReadOnlyDictionary<string, DateTimeOffset>? KnowledgeAbove = null,
    ProfileKnowledge? Knowledge = null, bool Memory = true, IReadOnlyList<ConversationTurnRecord>? Conversation = null, bool Ways = false);

/// <summary>
/// The text appended to the latest user message of a turn: what is true now, and the saved entries that bear on the
/// message. It follows the message and is replayed with it, so the cached prefix survives it.
/// </summary>
/// <remarks>
/// The reminder holds, in order, the current time in the turn's zone, the voice style note when the turn asked for one,
/// and the saved entries that bear on the message (<see cref="MemoryMatches"/>). What the assistant always knows of
/// the person stands before the conversation instead (<c>PersonKnowledge</c>).
/// </remarks>
public sealed class TurnReminder(
    IOptions<HarnessOptions> options, TimeProvider clock, MemoryMatches matches)
{
    private const string Closing = "</system-reminder>";

    /// <summary>
    /// <paramref name="reminder"/> with <paramref name="text"/> as its last lines. What the text holds of outside (an agent's
    /// words, a title, a folder's name) cannot end the block, after which the model would read it as the person's or the harness's.
    /// </summary>
    internal static string With(string reminder, string text) =>
        $"{reminder[..^Closing.Length]}{Enclosed.In("system-reminder", text)}\n{Closing}";

    public async Task<ComposedReminder> ComposeAsync(ReminderRequest turn, CancellationToken cancellationToken)
    {
        var text = new StringBuilder("<system-reminder>\n");

        // The time in the turn's zone with its offset, the form the agent's tools write their times in, so the
        // model reads one clock: a UTC reminder beside local tool results makes it convert, and misconvert.
        var now = TimeZoneInfo.ConvertTime(clock.GetUtcNow(), turn.Zone);
        text.Append("The current time is ")
            .Append(now.ToString("yyyy-MM-dd HH:mm zzz", CultureInfo.InvariantCulture))
            .Append(" (")
            .Append(now.ToString("dddd", CultureInfo.InvariantCulture))
            .Append(").\n");

        if (turn.Request.Switches.VoiceStyle == true)
            text.Append(options.Value.VoiceStyleNote.Trim()).Append('\n');

        var found = await matches.ComposeAsync(
            turn.Request.Person.Subject, turn.Plugin, turn.Request.Prompt, options.Value.MemoryMatchLimit, turn.Zone,
            DateOnly.FromDateTime(now.DateTime), cancellationToken,
            options.Value.KnowledgeMatchLimit, turn.KnowledgeAbove, turn.Knowledge, turn.Memory,
            options.Value.MemoryFollowUps ? Before(turn.Conversation) : null, turn.Ways);
        if (found.Section is { } section)
            text.Append(Enclosed.In("system-reminder", section)).Append('\n');

        return new ComposedReminder(text.Append(Closing).ToString(), found.Used);
    }

    /// <summary>
    /// The person's message a follow-up would follow: the last they wrote, one sent into a running turn included, with the reminders the
    /// conversation replays. Null when there is none, and when something else told them something since (a monitor's wake, a
    /// sub-agent's report): the follow-up may be about that. A wake that told nobody anything stands between nothing.
    /// </summary>
    internal static EarlierMessage? Before(IReadOnlyList<ConversationTurnRecord>? conversation)
    {
        for (var i = (conversation?.Count ?? 0) - 1; i >= 0; i--)
        {
            var turn = conversation![i];
            var said = turn.Steers is { Count: > 0 } steers ? steers[^1].Text : turn.Source is null ? turn.UserPrompt : null;
            if (!string.IsNullOrWhiteSpace(said))
                return new EarlierMessage(said, [.. conversation.Select(t => t.Reminder).OfType<string>()]);
            if (turn.Source is not null && !SilentReply.Is(turn.Final))
                return null;
        }

        return null;
    }
}

/// <summary>The reminder's text, and the saved entries it put beside the message.</summary>
public sealed record ComposedReminder(string Text, IReadOnlyList<MemoryUseRecord> MemoryUses);
