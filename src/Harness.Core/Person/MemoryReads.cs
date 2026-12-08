using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Llm.Files;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Person;

/// <summary>
/// What a conversation has read of the person's own that the web tools ask before sending past: an entry of their memory
/// read whole (a <c>recall</c> whose result opened it, <see cref="RecallTool.ReadWhole"/>), or a picture or a document's
/// text read from the agent's mount, the person's photos and files. Either, in the running turn or in one the
/// conversation records, has the web tools ask the person before a query or an address leaves; after a photo or a
/// document, every time.
/// </summary>
/// <remarks>
/// The turn's own reads are noted as they happen; the recorded ones are read from the conversation's history the first
/// time a web tool asks, and only then, so a turn that calls no web tool reads nothing more.
/// </remarks>
internal sealed class MemoryReads(
    Func<CancellationToken, Task<IEnumerable<RecordedToolCall>>> recorded, IEnumerable<RecordedToolCall> resumed, string? mount = null)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile bool _memory = resumed.Any(Opened);
    private volatile bool _files = resumed.Any(c => ReadOwn(c.Name.Name, c.Arguments, c.IsError, c.Outcome, mount));
    private bool _looked;

    /// <summary>Notes the result of a call of the running turn.</summary>
    public void Note(LlmToolCall call, ToolOutput output)
    {
        if (call.Name.Name == BaseTools.Recall && !output.IsError && RecallTool.ReadWhole(output.Summary))
            _memory = true;
        if (ReadOwn(call.Name.Name, call.Arguments, output.IsError, output.Outcome, mount))
            _files = true;
    }

    /// <summary>What the conversation has read of the person's own, in this turn or a recorded one.</summary>
    public async Task<PrivateRead> ReadAsync(CancellationToken cancellationToken)
    {
        if (!_looked && !(_memory && _files))
        {
            await _gate.WaitAsync(cancellationToken);
            try
            {
                if (!_looked)
                {
                    foreach (var call in await recorded(cancellationToken))
                    {
                        if (Opened(call))
                            _memory = true;
                        if (ReadOwn(call.Name.Name, call.Arguments, call.IsError, call.Outcome, mount))
                            _files = true;
                    }

                    _looked = true;
                }
            }
            finally
            {
                _gate.Release();
            }
        }

        return _files ? PrivateRead.Files : _memory ? PrivateRead.Memory : PrivateRead.None;
    }

    private static bool Opened(RecordedToolCall call) =>
        call.Name.Name == BaseTools.Recall && !call.IsError && RecallTool.ReadWhole(call.Summary);

    // A read under the agent's mount that showed a picture or read a document's text.
    private static bool ReadOwn(string tool, System.Text.Json.JsonElement arguments, bool isError, string? outcome, string? mount) =>
        mount is not null && tool == FileTools.Read && !isError
        && outcome is not null && (outcome == FileTools.PictureOutcome || outcome.StartsWith(FileTools.DocumentOutcome, StringComparison.Ordinal))
        && arguments.ValueKind == System.Text.Json.JsonValueKind.Object
        && arguments.TryGetProperty("path", out var path) && path.ValueKind == System.Text.Json.JsonValueKind.String
        && (path.GetString() ?? "").Trim() is var p && (p == mount || p.StartsWith(mount + "/", StringComparison.Ordinal));
}

/// <summary>What a conversation has read of the person's own, the strongest first.</summary>
internal enum PrivateRead
{
    None,

    /// <summary>An entry of their memory, read whole.</summary>
    Memory,

    /// <summary>A photo or a document of theirs, from the agent's mount.</summary>
    Files,
}
