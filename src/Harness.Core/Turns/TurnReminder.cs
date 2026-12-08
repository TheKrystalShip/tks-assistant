using System.Globalization;
using System.Text;

using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Person;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Turns;

/// <summary>The turn a reminder is composed for.</summary>
/// <param name="Plugin">The plugin the turn belongs to.</param>
/// <param name="Request">The turn as the plugin opened it.</param>
/// <param name="Zone">The turn's time zone (<see cref="TurnZone"/>).</param>
/// <param name="KnowledgeAbove">
/// The sections of the agent's knowledge that stand beside an earlier message the conversation still replays: each key,
/// and when that message's turn began. They are not written out again.
/// </param>
/// <param name="FilesAbove">
/// The files of the agent's indexed mount that stand beside an earlier message the conversation still replays: each whole path,
/// and when that message's turn began. They are not written out again.
/// </param>
public sealed record ReminderRequest(
    string Plugin, TurnRequest Request, TimeZoneInfo Zone, IReadOnlyDictionary<string, DateTimeOffset>? KnowledgeAbove = null,
    IReadOnlyDictionary<string, DateTimeOffset>? FilesAbove = null);

/// <summary>
/// The text appended to the latest user message of a turn: what is true now, and the saved entries that bear on the
/// message. It follows the message and is replayed with it, so the cached prefix survives it.
/// </summary>
/// <remarks>
/// The reminder holds, in order, the current time in the turn's zone, the voice style note when the turn asked for one,
/// the saved entries that bear on the message (<see cref="MemoryMatches"/>) and the files of an indexed mount that do
/// (<see cref="Files.FileMatches"/>). What the assistant always knows of
/// the person stands before the conversation instead (<c>PersonKnowledge</c>).
/// </remarks>
public sealed class TurnReminder(
    IOptions<HarnessOptions> options, TimeProvider clock, MemoryMatches matches, Files.FileMatches files)
{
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
            turn.Request.Person.Subject, turn.Plugin, turn.Request.Prompt, options.Value.MemoryMatchLimit, options.Value.MemoryMatchFloor, turn.Zone,
            DateOnly.FromDateTime(now.DateTime), cancellationToken,
            options.Value.KnowledgeMatchLimit, options.Value.KnowledgeMatchFloor, turn.KnowledgeAbove);
        if (found.Section is { } section)
            text.Append(section).Append('\n');

        // The files of an indexed mount that bear on it stand in a block of their own after the memory's.
        var seen = await files.ComposeAsync(turn.Request.Person.Subject, turn.Plugin, turn.Request.Prompt, turn.FilesAbove, cancellationToken);
        if (seen.Section is { } block)
            text.Append(block).Append('\n');

        return new ComposedReminder(text.Append("</system-reminder>").ToString(), [.. found.Used, .. seen.Used]);
    }
}

/// <summary>The reminder's text, and the saved entries it put beside the message.</summary>
public sealed record ComposedReminder(string Text, IReadOnlyList<MemoryUseRecord> MemoryUses);
