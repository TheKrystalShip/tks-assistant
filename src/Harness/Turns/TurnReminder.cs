using System.Globalization;
using System.Text;

using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Harness.Turns;

/// <summary>What a <see cref="IReminderSource"/> is told about the turn it contributes to.</summary>
/// <param name="Plugin">The plugin the turn belongs to.</param>
/// <param name="Request">The turn as the plugin opened it.</param>
public sealed record ReminderRequest(string Plugin, TurnRequest Request);

/// <summary>
/// A part of the reminder that belongs to the harness and varies by turn, such as the index of the
/// person's memories. Sources are registered with the container and asked for every turn.
/// </summary>
public interface IReminderSource
{
    /// <summary>The block to add, as text ready to place inside the reminder; null or blank adds nothing.</summary>
    ValueTask<string?> BlockAsync(ReminderRequest turn, CancellationToken cancellationToken);
}

/// <summary>
/// The text appended to the latest user message of a turn: what is true now and what the plugin sent for
/// this turn only. It follows the conversation, so the cached prefix survives it, and it is never
/// recorded.
/// </summary>
/// <remarks>
/// The reminder holds, in order, the current time, the voice style note when the turn asked for one, the
/// blocks of every <see cref="IReminderSource"/>, and the plugin's context blocks in the order it sent
/// them, each in a <c>&lt;context name="..."&gt;</c> element.
/// </remarks>
public sealed class TurnReminder(
    IOptions<HarnessOptions> options, TimeProvider clock, IEnumerable<IReminderSource> sources)
{
    private readonly IReminderSource[] _sources = [.. sources];

    public async Task<string> ComposeAsync(ReminderRequest turn, CancellationToken cancellationToken)
    {
        var text = new StringBuilder("<system-reminder>\n");

        // The host's local time with its offset, the form a plugin's tools write their times in, so the
        // model reads one clock: a UTC reminder beside local tool results made it convert, and misconvert.
        var now = clock.GetLocalNow();
        text.Append("The current time is ")
            .Append(now.ToString("yyyy-MM-dd HH:mm zzz", CultureInfo.InvariantCulture))
            .Append(" (")
            .Append(now.ToString("dddd", CultureInfo.InvariantCulture))
            .Append(").\n");

        if (turn.Request.Switches.VoiceStyle == true)
            text.Append(options.Value.VoiceStyleNote.Trim()).Append('\n');

        foreach (var source in _sources)
        {
            var block = await source.BlockAsync(turn, cancellationToken);
            if (!string.IsNullOrWhiteSpace(block))
                text.Append(block.Trim()).Append('\n');
        }

        foreach (var block in turn.Request.Context)
        {
            if (string.IsNullOrWhiteSpace(block.Text))
                continue;

            text.Append("<context name=\"").Append(block.Name.Replace("\"", "'", StringComparison.Ordinal)).Append("\">\n")
                .Append(block.Text.Trim()).Append("\n</context>\n");
        }

        return text.Append("</system-reminder>").ToString();
    }
}
