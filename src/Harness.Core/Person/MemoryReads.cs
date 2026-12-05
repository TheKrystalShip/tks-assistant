using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Person;

/// <summary>
/// Whether a conversation has read an entry of the person's memory whole: a <c>recall</c> whose result opened the entry
/// (<see cref="RecallTool.ReadWhole"/>), in the running turn or in one the conversation records. From then on what the
/// memory held is in the conversation, and the web tools ask the person before a query or an address leaves.
/// </summary>
/// <remarks>
/// The turn's own reads are noted as they happen; the recorded ones are read from the conversation's history the first
/// time a web tool asks, and only then, so a turn that calls no web tool reads nothing more.
/// </remarks>
internal sealed class MemoryReads(
    Func<CancellationToken, Task<IEnumerable<RecordedToolCall>>> recorded, IEnumerable<RecordedToolCall> resumed)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile bool _read = resumed.Any(Opened);
    private bool _looked;

    /// <summary>Notes the result of a call of the running turn.</summary>
    public void Note(LlmToolCall call, ToolOutput output)
    {
        if (call.Name.Name == BaseTools.Recall && !output.IsError && RecallTool.ReadWhole(output.Summary))
            _read = true;
    }

    /// <summary>Whether the conversation has read an entry whole, in this turn or a recorded one.</summary>
    public async Task<bool> AnyAsync(CancellationToken cancellationToken)
    {
        if (_read)
            return true;

        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (!_looked)
            {
                if ((await recorded(cancellationToken)).Any(Opened))
                    _read = true;
                _looked = true;
            }
        }
        finally
        {
            _gate.Release();
        }

        return _read;
    }

    private static bool Opened(RecordedToolCall call) =>
        call.Name.Name == BaseTools.Recall && !call.IsError && RecallTool.ReadWhole(call.Summary);
}
