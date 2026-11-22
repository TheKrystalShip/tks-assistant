using System.Globalization;
using System.Text;

using Microsoft.Extensions.Options;

using TheKrystalShip.Harness.Turns;
using TheKrystalShip.Llm.Interfaces;

namespace TheKrystalShip.Harness.Memory;

/// <summary>
/// The memory index of a turn's reminder: the person's memories as one line each, newest first, within a
/// share of the slot's window.
/// </summary>
/// <remarks>
/// <para>
/// A line is the key and the summary; a memory another plugin wrote says which. The bodies are not here:
/// <c>recall</c> reads one in full. A person's memories past the budget are counted in a closing line, so
/// the index never grows with what they have stored.
/// </para>
/// <para>
/// A person with no memories adds nothing to the reminder.
/// </para>
/// </remarks>
internal sealed class MemoryIndexSource(
    IMemoryStore memories, ILlmContextWindow window, IOptions<HarnessOptions> options) : IReminderSource
{
    /// <summary>The characters per token the budget assumes.</summary>
    private const double CharsPerToken = 3.5;

    /// <summary>The window assumed before the server has told the harness one.</summary>
    private const int FallbackWindow = 4096;

    public async ValueTask<string?> BlockAsync(ReminderRequest turn, CancellationToken cancellationToken)
    {
        var standing = await memories.ListAsync(turn.Request.Person.Subject, cancellationToken);
        if (standing.Count == 0)
            return null;

        var known = await window.GetAsync(cancellationToken);
        var tokens = known > 0 ? known : FallbackWindow;
        var budget = (int)(tokens * options.Value.MemoryIndexShare * CharsPerToken);

        var block = new StringBuilder("<memory>\n")
            .Append("What you remember about this person, newest first. recall(key) reads one in full.\n");
        var listed = 0;
        foreach (var memory in standing)
        {
            var line = Line(memory, turn.Plugin);
            if (listed > 0 && block.Length + line.Length > budget)
                break;

            block.Append(line);
            listed++;
        }

        if (listed < standing.Count)
            block.Append("- ").Append(standing.Count - listed).Append(" older memories are not listed here.\n");

        return block.Append("</memory>").ToString();
    }

    private static string Line(Llm.Models.MemoryRecord memory, string plugin)
    {
        var via = string.Equals(memory.Plugin, plugin, StringComparison.Ordinal) ? "" : $", via {memory.Plugin}";
        return $"- {memory.Key}: {memory.Summary} ({memory.WrittenAt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}{via})\n";
    }
}
