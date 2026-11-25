using System.Text.Json;

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Conversation;

/// <summary>
/// The sync of the stores' entries (<see cref="ISyncStore"/>) over the database file they share.
/// </summary>
public sealed class SqliteSyncStore : ISyncStore
{
    /// <summary>The most a page of entries holds in payload and attachment bytes; a page holds at least one entry.</summary>
    internal const int PageByteBudget = 4 * 1024 * 1024;

    private readonly string _connectionString;
    private readonly IConversationStore _conversations;

    public SqliteSyncStore(IOptions<ConversationOptions> conversation, SqliteConversationStore conversations)
    {
        _conversations = conversations;
        var path = SqliteConversationStore.DatabasePathOf(conversation.Value);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            DefaultTimeout = 5,
        }.ToString();

        // The sync reads and writes every store's table, so it stands them up whichever store the host built first.
        using var connection = Open();
        StoreSchema.Ensure(connection, path);
        SqliteConversationStore.CreateTables(connection);
        SqliteMemoryStore.CreateTables(connection);
        SqlitePersonStore.CreateTables(connection);
        SqliteApprovalStore.CreateTables(connection);
    }

    public Task StampAsync(string plugin, string scope, string home, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, async () =>
        {
            List<string> unplaced = [];
            using (var connection = Open())
            using (var cmd = connection.CreateCommand())
            {
                var (low, high) = SyncConversations.RangeOf(scope);
                cmd.CommandText =
                    """
                    SELECT DISTINCT c.conversation_id FROM conversation_entries c
                    WHERE c.plugin = $plugin AND c.conversation_id >= $low AND c.conversation_id < $high
                      AND NOT EXISTS (SELECT 1 FROM conversation_entries m
                                      WHERE m.plugin = c.plugin AND m.conversation_id = c.conversation_id AND m.kind = 'moved');
                    """;
                cmd.Parameters.AddWithValue("$plugin", plugin);
                cmd.Parameters.AddWithValue("$low", low);
                cmd.Parameters.AddWithValue("$high", high);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                    unplaced.Add(reader.GetString(0));
            }

            foreach (var key in unplaced)
                await _conversations.PlaceAsync(plugin, key, home, cancellationToken);
        });

    public Task<SyncConversationPage> ReadConversationsAsync(
        string plugin, string scope, long after, int limit, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () =>
        {
            using var connection = Open();
            var ctx = new HashContext(connection);
            var (low, high) = SyncConversations.RangeOf(scope);

            using var cmd = connection.CreateCommand();
            cmd.CommandText =
                """
                SELECT e.id, e.conversation_id, e.kind, e.created_at, e.payload, e.replay_from, h.hash FROM conversation_entries e
                LEFT JOIN sync_hashes h ON h.store = 'conversation' AND h.row_id = e.id
                WHERE e.plugin = $plugin AND e.conversation_id >= $low AND e.conversation_id < $high AND e.id > $after
                ORDER BY e.id LIMIT $take;
                """;
            cmd.Parameters.AddWithValue("$plugin", plugin);
            cmd.Parameters.AddWithValue("$low", low);
            cmd.Parameters.AddWithValue("$high", high);
            cmd.Parameters.AddWithValue("$after", after);
            cmd.Parameters.AddWithValue("$take", limit + 1);

            var rows = new List<(long Id, string Key, string Kind, string CreatedAt, string Payload, long? Replay, string? Hash)>();
            using (var reader = cmd.ExecuteReader())
                while (reader.Read())
                    rows.Add((reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                        reader.IsDBNull(5) ? null : reader.GetInt64(5), reader.IsDBNull(6) ? null : reader.GetString(6)));

            var entries = new List<SyncConversationEntry>();
            var attachments = new List<SyncAttachment>();
            var named = new HashSet<string>(StringComparer.Ordinal);
            long bytes = 0, next = after;
            var more = rows.Count > limit;
            foreach (var row in rows.Take(limit))
            {
                if (entries.Count > 0 && bytes > PageByteBudget)
                {
                    more = true;
                    break;
                }

                next = row.Id;
                var hash = row.Hash ?? SyncConversations.HashOfRow(ctx, row.Id, plugin, row.Key, row.Kind, row.CreatedAt, row.Payload, row.Replay);
                if (hash is null)
                    continue;

                if (SyncConversations.Canonical(ctx, row.Key, row.Kind, row.Payload) is not { } canonical)
                    continue;

                var replay = row.Replay is { } from ? SyncConversations.HashOf(ctx, from) : null;
                entries.Add(new SyncConversationEntry(hash, row.Id, SyncConversations.IdOf(row.Key)!, row.Kind, row.CreatedAt, canonical, replay));
                bytes += canonical.Length;

                foreach (var attachment in AttachmentsOf(connection, plugin, scope, row.Kind, row.Payload))
                    if (named.Add(attachment.Id))
                    {
                        attachments.Add(attachment);
                        bytes += attachment.Bytes.Length;
                    }
            }

            ctx.Flush();
            return new SyncConversationPage(entries, attachments, next, more);
        });

    // The claimed attachments a turn's or a start's record names, with their bytes.
    private static IEnumerable<SyncAttachment> AttachmentsOf(SqliteConnection connection, string plugin, string scope, string kind, string payload)
    {
        if (kind is not ("turn" or "started"))
            yield break;

        var named = JsonSerializer.Deserialize(payload, StoreJsonContext.Default.AttachmentsPayload)?.Attachments;
        if (named is not { Count: > 0 })
            yield break;

        foreach (var attachment in named)
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText =
                "SELECT conversation_id, kind, name, mime, size, created_at, bytes FROM attachments "
                + "WHERE plugin = $plugin AND id = $id AND owner = $owner AND conversation_id IS NOT NULL;";
            cmd.Parameters.AddWithValue("$plugin", plugin);
            cmd.Parameters.AddWithValue("$id", attachment.Id);
            cmd.Parameters.AddWithValue("$owner", scope);
            using var reader = cmd.ExecuteReader();
            if (!reader.Read() || SyncConversations.IdOf(reader.GetString(0)) is not { } conversation)
                continue;

            yield return new SyncAttachment(
                SyncHash.Attachment(plugin, attachment.Id), conversation, attachment.Id, reader.GetString(1), reader.GetString(2),
                reader.GetString(3), reader.GetInt64(4), reader.GetString(5), (byte[])reader[6]);
        }
    }

    public Task<SyncKeyedPage> ReadMemoryAsync(string person, long after, int limit, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => ReadKeyed(
            "SELECT e.id, e.plugin, e.memory_key, e.kind, e.created_at, e.payload, 'memory', h.hash FROM memory_entries e "
            + "LEFT JOIN sync_hashes h ON h.store = 'memory' AND h.row_id = e.id WHERE e.person = $person AND e.id > $after ORDER BY e.id LIMIT $take;",
            person, SyncHash.MemoryTag, after, limit, _ => true));

    public Task<SyncKeyedPage> ReadProfileAsync(
        string person, Func<string, bool> admit, long after, int limit, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => ReadKeyed(
            "SELECT e.id, e.plugin, e.entry_key, e.kind, e.created_at, e.payload, e.section, h.hash FROM person_entries e "
            + "LEFT JOIN sync_hashes h ON h.store = 'profile' AND h.row_id = e.id WHERE e.person = $person AND e.id > $after ORDER BY e.id LIMIT $take;",
            person, SyncHash.ProfileTag, after, limit, admit));

    private SyncKeyedPage ReadKeyed(string sql, string person, string store, long after, int limit, Func<string, bool> admit)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$person", person);
        cmd.Parameters.AddWithValue("$after", after);
        cmd.Parameters.AddWithValue("$take", limit + 1);

        var entries = new List<SyncKeyedEntry>();
        var pending = new HashContext(connection);
        long next = after, bytes = 0;
        var more = false;
        var scanned = 0;
        using (var reader = cmd.ExecuteReader())
            while (reader.Read())
            {
                if (scanned == limit || (entries.Count > 0 && bytes > PageByteBudget))
                {
                    more = true;
                    break;
                }

                scanned++;
                next = reader.GetInt64(0);
                var key = reader.GetString(2);
                if (!admit(key))
                    continue;

                var (plugin, kind, at, payload, section) =
                    (reader.GetString(1), reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetString(6));
                var hash = reader.IsDBNull(7) ? KeyedHash(store, plugin, section, key, kind, at, payload) : reader.GetString(7);
                if (reader.IsDBNull(7))
                    pending.Pending.Add((store, next, hash));
                entries.Add(new SyncKeyedEntry(hash, next, plugin, key, kind, at, payload));
                bytes += payload.Length;
            }

        pending.Flush();
        return new SyncKeyedPage(entries, next, more);
    }

    private static string KeyedHash(string store, string plugin, string section, string key, string kind, string at, string payload) =>
        store == SyncHash.MemoryTag
            ? SyncHash.Memory(plugin, key, kind, at, payload)
            : SyncHash.Profile(plugin, section, key, kind, at, payload);

    public Task<SyncApprovalPage> ReadApprovalsAsync(
        string plugin, string person, long after, int limit, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () =>
        {
            using var connection = Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText =
                "SELECT e.id, e.permission, e.pattern, e.kind, e.title, e.created_at, h.hash FROM approval_entries e "
                + "LEFT JOIN sync_hashes h ON h.store = 'approval' AND h.row_id = e.id "
                + "WHERE e.plugin = $plugin AND e.person = $person AND e.id > $after ORDER BY e.id LIMIT $take;";
            cmd.Parameters.AddWithValue("$plugin", plugin);
            cmd.Parameters.AddWithValue("$person", person);
            cmd.Parameters.AddWithValue("$after", after);
            cmd.Parameters.AddWithValue("$take", limit + 1);

            var entries = new List<SyncApprovalEntry>();
            var pending = new HashContext(connection);
            long next = after;
            var more = false;
            using (var reader = cmd.ExecuteReader())
                while (reader.Read())
                {
                    if (entries.Count == limit)
                    {
                        more = true;
                        break;
                    }

                    next = reader.GetInt64(0);
                    var (permission, pattern, kind, title, at) =
                        (reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5));
                    var hash = reader.IsDBNull(6) ? SyncHash.Approval(plugin, permission, pattern, kind, at) : reader.GetString(6);
                    if (reader.IsDBNull(6))
                        pending.Pending.Add((SyncHash.ApprovalTag, next, hash));
                    entries.Add(new SyncApprovalEntry(hash, next, permission, pattern, kind, title, at));
                }

            pending.Flush();
            return new SyncApprovalPage(entries, next, more);
        });

    public Task<SyncWritten> WriteConversationsAsync(
        string plugin, string scope, IReadOnlyList<SyncConversationEntry> entries, IReadOnlyList<SyncAttachment> attachments,
        CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => Write(connection =>
        {
            var (low, high) = SyncConversations.RangeOf(scope);
            var ctx = new HashContext(connection);
            FillConversations(ctx, plugin, low, high);
            ctx.Flush(connection);

            int added = 0, held = 0;
            List<string> missing = [], invalid = [];
            foreach (var attachment in attachments)
            {
                if (attachment.Hash != SyncHash.Attachment(plugin, attachment.Id))
                {
                    invalid.Add(attachment.Hash);
                    continue;
                }

                if (SaveAttachment(connection, plugin, scope, attachment))
                    added++;
                else
                    held++;
            }

            var written = new Dictionary<string, long>(StringComparer.Ordinal);
            long? Resolve(string hash) =>
                written.TryGetValue(hash, out var row)
                    ? row
                    : SyncHashes.Find(connection, SyncHash.ConversationTag, hash, "conversation_entries",
                        "e.plugin = $plugin AND e.conversation_id >= $low AND e.conversation_id < $high",
                        c =>
                        {
                            c.Parameters.AddWithValue("$plugin", plugin);
                            c.Parameters.AddWithValue("$low", low);
                            c.Parameters.AddWithValue("$high", high);
                        });

            foreach (var entry in entries)
            {
                if (SyncHash.Conversation(plugin, entry.Conversation, entry.Kind, entry.CreatedAt, entry.Payload, entry.ReplayFrom) != entry.Hash)
                {
                    invalid.Add(entry.Hash);
                    continue;
                }

                if (Resolve(entry.Hash) is { } existing)
                {
                    written[entry.Hash] = existing;
                    held++;
                    continue;
                }

                long? replay = null;
                if (entry.ReplayFrom is { } replayHash && (replay = Resolve(replayHash)) is null)
                {
                    missing.Add(entry.Hash);
                    continue;
                }

                string? stored;
                try
                {
                    stored = SyncConversations.Stored(scope, entry.Conversation, entry.Kind, entry.Payload, Resolve);
                }
                catch (JsonException)
                {
                    invalid.Add(entry.Hash);
                    continue;
                }

                if (stored is null)
                {
                    missing.Add(entry.Hash);
                    continue;
                }

                using var insert = connection.CreateCommand();
                insert.CommandText =
                    """
                    INSERT INTO conversation_entries (plugin, conversation_id, kind, created_at, payload, replay_from)
                    VALUES ($plugin, $key, $kind, $createdAt, $payload, $replay);
                    SELECT last_insert_rowid();
                    """;
                insert.Parameters.AddWithValue("$plugin", plugin);
                insert.Parameters.AddWithValue("$key", SyncConversations.KeyOf(scope, entry.Conversation));
                insert.Parameters.AddWithValue("$kind", entry.Kind);
                insert.Parameters.AddWithValue("$createdAt", entry.CreatedAt);
                insert.Parameters.AddWithValue("$payload", stored);
                insert.Parameters.AddWithValue("$replay", replay is { } r ? r : DBNull.Value);
                var row2 = Convert.ToInt64(insert.ExecuteScalar());
                SyncHashes.Put(connection, SyncHash.ConversationTag, row2, entry.Hash);
                written[entry.Hash] = row2;
                added++;
            }

            ctx.Flush(connection);
            return new SyncWritten(added, held, 0, missing, invalid);
        }));

    // An attachment the conversation claimed, as a claimed attachment of the person's: written when not held, and
    // claimed when held unclaimed. True when it was written.
    private static bool SaveAttachment(SqliteConnection connection, string plugin, string scope, SyncAttachment attachment)
    {
        using var insert = connection.CreateCommand();
        insert.CommandText =
            """
            INSERT OR IGNORE INTO attachments (plugin, id, owner, conversation_id, kind, name, mime, size, created_at, bytes)
            VALUES ($plugin, $id, $owner, $cid, $kind, $name, $mime, $size, $createdAt, $bytes);
            """;
        insert.Parameters.AddWithValue("$plugin", plugin);
        insert.Parameters.AddWithValue("$id", attachment.Id);
        insert.Parameters.AddWithValue("$owner", scope);
        insert.Parameters.AddWithValue("$cid", SyncConversations.KeyOf(scope, attachment.Conversation));
        insert.Parameters.AddWithValue("$kind", attachment.Kind);
        insert.Parameters.AddWithValue("$name", attachment.Name);
        insert.Parameters.AddWithValue("$mime", attachment.MimeType);
        insert.Parameters.AddWithValue("$size", attachment.Size);
        insert.Parameters.AddWithValue("$createdAt", attachment.CreatedAt);
        insert.Parameters.AddWithValue("$bytes", attachment.Bytes);
        if (insert.ExecuteNonQuery() > 0)
            return true;

        using var claim = connection.CreateCommand();
        claim.CommandText =
            "UPDATE attachments SET conversation_id = $cid WHERE plugin = $plugin AND id = $id AND owner = $owner AND conversation_id IS NULL;";
        claim.Parameters.AddWithValue("$cid", SyncConversations.KeyOf(scope, attachment.Conversation));
        claim.Parameters.AddWithValue("$plugin", plugin);
        claim.Parameters.AddWithValue("$id", attachment.Id);
        claim.Parameters.AddWithValue("$owner", scope);
        claim.ExecuteNonQuery();
        return false;
    }

    // Hashes the entries of the scope that were written before their hashes were kept.
    private static void FillConversations(HashContext ctx, string plugin, string low, string high)
    {
        List<(long Id, string Key, string Kind, string CreatedAt, string Payload, long? Replay)> rows = [];
        using (var cmd = ctx.Connection.CreateCommand())
        {
            cmd.CommandText =
                """
                SELECT e.id, e.conversation_id, e.kind, e.created_at, e.payload, e.replay_from FROM conversation_entries e
                WHERE e.plugin = $plugin AND e.conversation_id >= $low AND e.conversation_id < $high
                  AND NOT EXISTS (SELECT 1 FROM sync_hashes h WHERE h.store = 'conversation' AND h.row_id = e.id);
                """;
            cmd.Parameters.AddWithValue("$plugin", plugin);
            cmd.Parameters.AddWithValue("$low", low);
            cmd.Parameters.AddWithValue("$high", high);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                rows.Add((reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetInt64(5)));
        }

        foreach (var row in rows)
            SyncConversations.HashOfRow(ctx, row.Id, plugin, row.Key, row.Kind, row.CreatedAt, row.Payload, row.Replay);
    }

    public Task<SyncWritten> WriteMemoryAsync(string person, IReadOnlyList<SyncKeyedEntry> entries, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => Write(connection => WriteKeyed(
            connection, person, SyncHash.MemoryTag, "memory_entries", entries, _ => true,
            "INSERT INTO memory_entries (person, plugin, memory_key, kind, created_at, payload) VALUES ($person, $plugin, $key, $kind, $at, $payload); SELECT last_insert_rowid();",
            "SELECT e.id, e.plugin, e.memory_key, 'memory', e.kind, e.created_at, e.payload FROM memory_entries e WHERE e.person = $person "
            + "AND NOT EXISTS (SELECT 1 FROM sync_hashes h WHERE h.store = 'memory' AND h.row_id = e.id);")));

    public Task<SyncWritten> WriteProfileAsync(
        string person, Func<string, bool> admit, IReadOnlyList<SyncKeyedEntry> entries, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => Write(connection => WriteKeyed(
            connection, person, SyncHash.ProfileTag, "person_entries", entries, admit,
            "INSERT INTO person_entries (person, plugin, section, entry_key, kind, created_at, payload) VALUES ($person, $plugin, 'fact', $key, $kind, $at, $payload); SELECT last_insert_rowid();",
            "SELECT e.id, e.plugin, e.entry_key, e.section, e.kind, e.created_at, e.payload FROM person_entries e WHERE e.person = $person "
            + "AND NOT EXISTS (SELECT 1 FROM sync_hashes h WHERE h.store = 'profile' AND h.row_id = e.id);")));

    // The entries of a store keyed by a name, one person's: the ones the person lacks are written under them.
    private static SyncWritten WriteKeyed(
        SqliteConnection connection, string person, string store, string table, IReadOnlyList<SyncKeyedEntry> entries,
        Func<string, bool> admit, string insertSql, string unhashedSql)
    {
        var pending = new HashContext(connection);
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = unhashedSql;
            cmd.Parameters.AddWithValue("$person", person);
            List<(long, string, string, string, string, string, string)> rows = [];
            using (var reader = cmd.ExecuteReader())
                while (reader.Read())
                    rows.Add((reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                        reader.GetString(5), reader.GetString(6)));
            foreach (var (id, plugin, key, section, kind, at, payload) in rows)
                pending.Pending.Add((store, id, KeyedHash(store, plugin, section, key, kind, at, payload)));
            pending.Flush(connection);
        }

        int added = 0, held = 0, rejected = 0;
        List<string> invalid = [];
        foreach (var entry in entries)
        {
            if (!admit(entry.Key))
            {
                rejected++;
                continue;
            }

            if (KeyedHash(store, entry.Plugin, "fact", entry.Key, entry.Kind, entry.CreatedAt, entry.Payload) != entry.Hash)
            {
                invalid.Add(entry.Hash);
                continue;
            }

            if (SyncHashes.Find(connection, store, entry.Hash, table, "e.person = $person", c => c.Parameters.AddWithValue("$person", person)) is not null)
            {
                held++;
                continue;
            }

            using var insert = connection.CreateCommand();
            insert.CommandText = insertSql;
            insert.Parameters.AddWithValue("$person", person);
            insert.Parameters.AddWithValue("$plugin", entry.Plugin);
            insert.Parameters.AddWithValue("$key", entry.Key);
            insert.Parameters.AddWithValue("$kind", entry.Kind);
            insert.Parameters.AddWithValue("$at", entry.CreatedAt);
            insert.Parameters.AddWithValue("$payload", entry.Payload);
            SyncHashes.Put(connection, store, Convert.ToInt64(insert.ExecuteScalar()), entry.Hash);
            added++;
        }

        return new SyncWritten(added, held, rejected, [], invalid);
    }

    public Task<SyncWritten> WriteApprovalsAsync(
        string plugin, string person, IReadOnlyList<SyncApprovalEntry> entries, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => Write(connection =>
        {
            var pending = new HashContext(connection);
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText =
                    "SELECT e.id, e.permission, e.pattern, e.kind, e.created_at FROM approval_entries e WHERE e.plugin = $plugin AND e.person = $person "
                    + "AND NOT EXISTS (SELECT 1 FROM sync_hashes h WHERE h.store = 'approval' AND h.row_id = e.id);";
                cmd.Parameters.AddWithValue("$plugin", plugin);
                cmd.Parameters.AddWithValue("$person", person);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                    pending.Pending.Add((SyncHash.ApprovalTag, reader.GetInt64(0),
                        SyncHash.Approval(plugin, reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4))));
            }

            pending.Flush(connection);

            int added = 0, held = 0;
            List<string> invalid = [];
            foreach (var entry in entries)
            {
                if (SyncHash.Approval(plugin, entry.Permission, entry.Pattern, entry.Kind, entry.CreatedAt) != entry.Hash)
                {
                    invalid.Add(entry.Hash);
                    continue;
                }

                if (SyncHashes.Find(connection, SyncHash.ApprovalTag, entry.Hash, "approval_entries", "e.plugin = $plugin AND e.person = $person",
                        c =>
                        {
                            c.Parameters.AddWithValue("$plugin", plugin);
                            c.Parameters.AddWithValue("$person", person);
                        }) is not null)
                {
                    held++;
                    continue;
                }

                using var insert = connection.CreateCommand();
                insert.CommandText =
                    """
                    INSERT INTO approval_entries (person, plugin, permission, pattern, kind, title, created_at)
                    VALUES ($person, $plugin, $permission, $pattern, $kind, $title, $at);
                    SELECT last_insert_rowid();
                    """;
                insert.Parameters.AddWithValue("$person", person);
                insert.Parameters.AddWithValue("$plugin", plugin);
                insert.Parameters.AddWithValue("$permission", entry.Permission);
                insert.Parameters.AddWithValue("$pattern", entry.Pattern);
                insert.Parameters.AddWithValue("$kind", entry.Kind);
                insert.Parameters.AddWithValue("$title", entry.Title);
                insert.Parameters.AddWithValue("$at", entry.CreatedAt);
                SyncHashes.Put(connection, SyncHash.ApprovalTag, Convert.ToInt64(insert.ExecuteScalar()), entry.Hash);
                added++;
            }

            return new SyncWritten(added, held, 0, [], invalid);
        }));

    // One write transaction holding the write lock from the first read, so what a write finds absent is still absent
    // when it writes.
    private T Write<T>(Func<SqliteConnection, T> work)
    {
        using var connection = Open();
        Run(connection, "BEGIN IMMEDIATE");
        try
        {
            var result = work(connection);
            Run(connection, "COMMIT");
            return result;
        }
        catch
        {
            Run(connection, "ROLLBACK");
            throw;
        }
    }

    private static void Run(SqliteConnection connection, string sql)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }

    private static Task<T> Complete<T>(CancellationToken cancellationToken, Func<T> work)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<T>(cancellationToken);

        try
        {
            return Task.FromResult(work());
        }
        catch (Exception ex)
        {
            return Task.FromException<T>(ex);
        }
    }

    private static async Task Complete(CancellationToken cancellationToken, Func<Task> work)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await work();
    }
}
