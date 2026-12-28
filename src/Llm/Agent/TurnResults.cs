using System.Text;

using TheKrystalShip.Llm.Files;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Agent;

/// <summary>
/// The results of the running turn's calls, whole, in the order they came. A result that was cut for the model is read on
/// in here, under <see cref="FileTools.ResultsPath"/>.
/// </summary>
internal sealed class TurnResults(IConversationStore store, AgentTurn turn)
{
    private readonly OrderedDictionary<string, (string Text, string Tool)> _held = new(StringComparer.Ordinal);

    public void Hold(string callId, string tool, string text) => _held[callId] = (text, tool);

    /// <summary>
    /// The conversation's results by call id: the running turn's, then the recorded ones, newest first, the newest of two
    /// under one id standing.
    /// </summary>
    public TextMount Mount() => new(FileTools.ResultsPath, FileTools.ResultsAbout, async cancellationToken =>
    {
        var files = new List<TextFile>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(string id, string tool, string text)
        {
            if (seen.Add(id))
                files.Add(new TextFile(id, text, Encoding.UTF8.GetByteCount(text), tool));
        }

        for (var i = _held.Count - 1; i >= 0; i--)
        {
            var (id, result) = _held.GetAt(i);
            Add(id, result.Tool, result.Text);
        }

        var history = await store.GetHistoryAsync(turn.Plugin, turn.ConversationId, cancellationToken);
        for (var i = history.Count - 1; i >= 0; i--)
        {
            var calls = history[i].Turn?.Tools ?? [];
            for (var j = calls.Count - 1; j >= 0; j--)
                if (calls[j].CallId is { } id)
                    Add(id, calls[j].Name.Name, calls[j].Summary);
        }

        return files;
    });
}
