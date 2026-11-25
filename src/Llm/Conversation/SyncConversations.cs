using System.Text.Encodings.Web;
using System.Text.Json;

using Microsoft.Data.Sqlite;

namespace TheKrystalShip.Llm.Conversation;

/// <summary>
/// How a conversation entry is named and carried between harnesses: its key without the person's scope, its payload
/// with the scope and the row ids in it replaced by what they name, and its references as hashes.
/// </summary>
internal static class SyncConversations
{
    private const char ScopeSeparator = ':';

    /// <summary>The plugin's id of a stored key (what follows the person's scope); null for a key with no scope.</summary>
    public static string? IdOf(string key)
    {
        var at = key.IndexOf(ScopeSeparator);
        return at < 0 ? null : key[(at + 1)..];
    }

    public static string KeyOf(string scope, string id) => scope + ScopeSeparator + id;

    /// <summary>The range of stored keys under <paramref name="scope"/>: from <c>scope:</c> up to, not including, <c>scope;</c>.</summary>
    public static (string Low, string High) RangeOf(string scope) => (scope + ScopeSeparator, scope + (char)(ScopeSeparator + 1));

    /// <summary>
    /// The hash of the entry at <paramref name="rowId"/>, or null for an entry the sync does not name: a row that is
    /// not there, a key with no scope, or a reference to a row that is not there.
    /// </summary>
    public static string? HashOf(HashContext ctx, long rowId)
    {
        if (ctx.Memo.TryGetValue(rowId, out var known))
            return known;

        if (SyncHashes.Get(ctx.Connection, SyncHash.ConversationTag, rowId) is { } kept)
            return ctx.Memo[rowId] = kept;

        ctx.Memo[rowId] = null;
        using var cmd = ctx.Connection.CreateCommand();
        cmd.CommandText = "SELECT plugin, conversation_id, kind, created_at, payload, replay_from FROM conversation_entries WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", rowId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            return null;

        var plugin = reader.GetString(0);
        var key = reader.GetString(1);
        var kind = reader.GetString(2);
        var createdAt = reader.GetString(3);
        var payload = reader.GetString(4);
        long? replay = reader.IsDBNull(5) ? null : reader.GetInt64(5);
        reader.Close();

        return ctx.Memo[rowId] = Keep(ctx, rowId, Compute(ctx, plugin, key, kind, createdAt, payload, replay));
    }

    /// <summary>The hash of the entry at <paramref name="rowId"/> whose columns the caller holds: kept, or computed and kept.</summary>
    public static string? HashOfRow(
        HashContext ctx, long rowId, string plugin, string key, string kind, string createdAt, string payload, long? replayFrom)
    {
        if (ctx.Memo.TryGetValue(rowId, out var known))
            return known;

        var hash = SyncHashes.Get(ctx.Connection, SyncHash.ConversationTag, rowId)
            ?? Keep(ctx, rowId, Compute(ctx, plugin, key, kind, createdAt, payload, replayFrom));
        return ctx.Memo[rowId] = hash;
    }

    private static string? Keep(HashContext ctx, long rowId, string? hash)
    {
        if (hash is not null)
            ctx.Pending.Add((SyncHash.ConversationTag, rowId, hash));
        return hash;
    }

    // The hash of an entry's stored columns.
    private static string? Compute(
        HashContext ctx, string plugin, string key, string kind, string createdAt, string payload, long? replayFrom)
    {
        if (IdOf(key) is not { } id || Canonical(ctx, key, kind, payload) is not { } canonical)
            return null;

        string? replay = null;
        if (replayFrom is { } from && (replay = HashOf(ctx, from)) is null)
            return null;

        return SyncHash.Conversation(plugin, id, kind, createdAt, canonical, replay);
    }

    /// <summary>
    /// The payload as it travels and is hashed: the person's scope out of a turn's conversation id, a verdict's turn
    /// and a branch's cut as hashes, a branch's parent as its plugin id. Null when it names a row that is not there.
    /// </summary>
    public static string? Canonical(HashContext ctx, string key, string kind, string payload)
    {
        try
        {
            return CanonicalOf(ctx, key, kind, payload);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? CanonicalOf(HashContext ctx, string key, string kind, string payload)
    {
        switch (kind)
        {
            case "turn" or "started" or "step" or "result":
                return Swap(payload, key, IdOf(key)!);
            case "feedback":
            {
                var stored = JsonSerializer.Deserialize(payload, StoreJsonContext.Default.FeedbackPayload);
                return stored is not null && HashOf(ctx, stored.TurnId) is { } turn
                    ? JsonSerializer.Serialize(new SyncFeedbackPayload(turn, stored.Rating, stored.Note), StoreJsonContext.Default.SyncFeedbackPayload)
                    : null;
            }
            case "branched":
            {
                var stored = JsonSerializer.Deserialize(payload, StoreJsonContext.Default.BranchPayload);
                if (stored is null || IdOf(stored.Parent) is not { } parent)
                    return null;

                string? through = null;
                if (stored.ThroughRecordId is { } cut && (through = HashOf(ctx, cut)) is null)
                    return null;

                return JsonSerializer.Serialize(new SyncBranchPayload(parent, through), StoreJsonContext.Default.SyncBranchPayload);
            }
            default:
                return payload;
        }
    }

    /// <summary>
    /// The stored payload of an entry that arrived in its canonical form, filed under <paramref name="scope"/>;
    /// <paramref name="resolve"/> answers the row a hash names. Null when a hash names no row held.
    /// </summary>
    public static string? Stored(string scope, string id, string kind, string canonical, Func<string, long?> resolve)
    {
        switch (kind)
        {
            case "turn" or "started" or "step" or "result":
                return Swap(canonical, id, KeyOf(scope, id));
            case "feedback":
            {
                var wire = JsonSerializer.Deserialize(canonical, StoreJsonContext.Default.SyncFeedbackPayload);
                return wire is not null && resolve(wire.Turn) is { } turn
                    ? JsonSerializer.Serialize(new FeedbackPayload(turn, wire.Rating, wire.Note), StoreJsonContext.Default.FeedbackPayload)
                    : null;
            }
            case "branched":
            {
                var wire = JsonSerializer.Deserialize(canonical, StoreJsonContext.Default.SyncBranchPayload);
                if (wire is null)
                    return null;

                long? cut = null;
                if (wire.Through is { } through && (cut = resolve(through)) is null)
                    return null;

                return JsonSerializer.Serialize(new BranchPayload(KeyOf(scope, wire.Parent), cut), StoreJsonContext.Default.BranchPayload);
            }
            default:
                return canonical;
        }
    }

    // The turn record names its own conversation as a property; the first one that names this key becomes the
    // other spelling. A property holds quotes escaped, so the quoted text only ever matches a property.
    private static string Swap(string payload, string from, string to)
    {
        var oldText = Property(from);
        var at = payload.IndexOf(oldText, StringComparison.Ordinal);
        return at < 0 ? payload : string.Concat(payload.AsSpan(0, at), Property(to), payload.AsSpan(at + oldText.Length));
    }

    private static string Property(string conversationId) =>
        "\"conversationId\":\"" + JsonEncodedText.Encode(conversationId, JavaScriptEncoder.Default).ToString() + "\"";
}

/// <summary>
/// The connection a hash is worked out on, the hashes already worked out for rows, and the ones to keep once the
/// read that needed them is done.
/// </summary>
internal sealed class HashContext(SqliteConnection connection)
{
    public SqliteConnection Connection { get; } = connection;

    public Dictionary<long, string?> Memo { get; } = [];

    public List<(string Store, long Row, string Hash)> Pending { get; } = [];

    /// <summary>Keeps the hashes worked out, in one write.</summary>
    public void Flush() => Flush(Connection, inTransaction: false);

    /// <summary>Keeps the hashes worked out inside the transaction <paramref name="connection"/> holds.</summary>
    public void Flush(SqliteConnection connection) => Flush(connection, inTransaction: true);

    private void Flush(SqliteConnection connection, bool inTransaction)
    {
        if (Pending.Count == 0)
            return;

        if (inTransaction)
            foreach (var (store, row, hash) in Pending)
                SyncHashes.Put(connection, store, row, hash);
        else
            SyncHashes.PutAll(connection, Pending);
        Pending.Clear();
    }
}
