using System.Text.Json;

using Microsoft.Data.Sqlite;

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

    // Takes the results in `gone` out of what was cleared, in every conversation under the prefix: a result cut to fit stands
    // as a part of its text, and a result that was rewritten stands as it was rewritten.
    private static void ForgetCleared(
        SqliteConnection connection, string plugin, string conversationPrefix, HashSet<(string CallId, int Characters)> gone)
    {
        if (gone.Count == 0)
            return;

        var found = new List<(long Id, ClearedContext What)>();
        using (var select = connection.CreateCommand())
        {
            select.CommandText =
                """
                SELECT id, payload FROM conversation_entries
                WHERE plugin = $plugin AND substr(conversation_id, 1, length($prefix)) = $prefix AND kind = $cleared;
                """;
            select.Parameters.AddWithValue("$plugin", plugin);
            select.Parameters.AddWithValue("$prefix", conversationPrefix);
            select.Parameters.AddWithValue("$cleared", KindCleared);
            using var reader = select.ExecuteReader();
            while (reader.Read())
                if (JsonSerializer.Deserialize(reader.GetString(1), StoreJsonContext.Default.ClearedContext) is { } what)
                    found.Add((reader.GetInt64(0), what));
        }

        foreach (var (id, what) in found)
        {
            var left = what.Results.Where(r => !gone.Contains((r.CallId, r.Characters))).ToList();
            if (left.Count == what.Results.Count)
                continue;
            using var update = connection.CreateCommand();
            update.CommandText = "UPDATE conversation_entries SET payload = $payload WHERE id = $id;";
            update.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(what with { Results = left }, StoreJsonContext.Default.ClearedContext));
            update.Parameters.AddWithValue("$id", id);
            update.ExecuteNonQuery();
        }
    }
}
