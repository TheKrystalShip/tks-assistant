using System.Text.Json;

using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Conversation;

// What the requests of a conversation were sent without: one `cleared` entry for each time the context fitter made room. The
// ones after the latest checkpoint stand together. A rewind or a branch that leaves out the turn they were written in leaves
// them out too, since the calls they name are its calls.
public sealed partial class SqliteConversationStore
{
    // A `cleared` entry: its id in the log and what it took out.
    private readonly record struct ClearedMark(long Id, ClearedContext What);

    public Task AppendClearedAsync(
        string plugin, string conversationId, ClearedContext cleared, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () =>
        {
            Insert(Required(plugin), conversationId, KindCleared, _clock.GetUtcNow(),
                JsonSerializer.Serialize(cleared, StoreJsonContext.Default.ClearedContext));
        });
}
