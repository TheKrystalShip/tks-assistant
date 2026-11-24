using System.Globalization;
using System.Text;

using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Harness.Turns;

/// <summary>The turn a reminder is composed for.</summary>
/// <param name="Plugin">The plugin the turn belongs to.</param>
/// <param name="Request">The turn as the plugin opened it.</param>
/// <param name="Zone">The turn's time zone (<see cref="TurnZone"/>).</param>
public sealed record ReminderRequest(string Plugin, TurnRequest Request, TimeZoneInfo Zone);

/// <summary>
/// The text appended to the latest user message of a turn: what is true now and what the plugin sent for
/// this turn only. It follows the conversation, so the cached prefix survives it, and it is never
/// recorded.
/// </summary>
/// <remarks>
/// The reminder holds, in order, the current time in the turn's zone, the voice style note when the turn asked for one, and the
/// plugin's context blocks in the order it sent them, each in a <c>&lt;context name="..."&gt;</c> element. What the
/// assistant knows of the person stands before the conversation instead (<c>PersonKnowledge</c>).
/// </remarks>
public sealed class TurnReminder(
    IOptions<HarnessOptions> options, TimeProvider clock)
{
    public Task<string> ComposeAsync(ReminderRequest turn, CancellationToken cancellationToken)
    {
        var text = new StringBuilder("<system-reminder>\n");

        // The time in the turn's zone with its offset, the form the plugin's tools write their times in, so the
        // model reads one clock: a UTC reminder beside local tool results makes it convert, and misconvert.
        var now = TimeZoneInfo.ConvertTime(clock.GetUtcNow(), turn.Zone);
        text.Append("The current time is ")
            .Append(now.ToString("yyyy-MM-dd HH:mm zzz", CultureInfo.InvariantCulture))
            .Append(" (")
            .Append(now.ToString("dddd", CultureInfo.InvariantCulture))
            .Append(").\n");

        if (turn.Request.Switches.VoiceStyle == true)
            text.Append(options.Value.VoiceStyleNote.Trim()).Append('\n');

        foreach (var block in turn.Request.Context)
        {
            if (string.IsNullOrWhiteSpace(block.Text))
                continue;

            text.Append("<context name=\"").Append(block.Name.Replace("\"", "'", StringComparison.Ordinal)).Append("\">\n")
                .Append(block.Text.Trim()).Append("\n</context>\n");
        }

        return Task.FromResult(text.Append("</system-reminder>").ToString());
    }
}
