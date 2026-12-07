using System.Text.Json;

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Conversation;

/// <summary>
/// Durable memory in SQLite: a log of writes and tombstones (<c>memory_entries</c>), resolved latest-wins per
/// <c>(person, agent, key)</c>, and a full-text index of what stands (<c>memory_search</c>). Rewriting an entry appends,
/// so the log keeps what it used to say; forgetting one erases every text it was written with and appends a tombstone,
/// so the log keeps only that the key was forgotten, and when.
/// <para>
/// An entry belongs to a person and to the agent that wrote it, which is the <c>plugin</c> column: the key and every read
/// are per agent, so one agent's entries are invisible to another. The store shares the conversation store's database
/// file (<see cref="ConversationOptions.DatabasePath"/>): one file holds this assistant's whole durable state. Each call
/// opens a pooled connection; writes are serialised through a process lock (SQLite is single-writer) while WAL lets reads
/// run concurrently. SQLite performs its work synchronously on the calling thread; the async methods complete before
/// they return and honour only a cancellation requested before the call.
/// </para>
/// <para>
/// The index is FTS5 with the <c>unicode61</c> tokenizer folding accents, and each word of a query matches as a prefix.
/// Nothing in it knows a language.
/// </para>
/// <para>
/// A private entry (<see cref="MemoryRecord.Private"/>) is indexed by its summary alone, its sealed text is kept in its
/// payload, and its write erases every earlier text of its key from the log, so nothing of it stands in clear but the
/// summary.
/// </para>
/// </summary>
public sealed class SqliteMemoryStore : IMemoryStore
{
    /// <summary>A memory as it stands: the newest write under a key is what it says.</summary>
    private const string KindWrite = "write";

    /// <summary>
    /// A forgotten memory. Append-only and latest-wins exactly like the conversation store's
    /// soft-delete tombstone: the writes stay in the log, and a later write of the same key is newer
    /// than the tombstone, so re-remembering something is an append rather than an undelete.
    /// </summary>
    private const string KindForgotten = "forgotten";

    private readonly string _connectionString;
    private readonly string _databasePath;
    private readonly TimeProvider _clock;

    // SQLite is single-writer; serialise writes so concurrent turns never hit "database is locked".
    private readonly object _writeGate = new();

    public SqliteMemoryStore(IOptions<ConversationOptions> conversation, TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;

        // The same default-path rule as SqliteConversationStore, because it is the same file: a
        // configured path wins, otherwise a file beside the host binary so the store always has a home.
        _databasePath = string.IsNullOrWhiteSpace(conversation.Value.DatabasePath)
            ? Path.Combine(AppContext.BaseDirectory, "conversations.db")
            : conversation.Value.DatabasePath;

        var directory = Path.GetDirectoryName(Path.GetFullPath(_databasePath));
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            DefaultTimeout = 5,
        }.ToString();

        Initialize();
    }

    private void Initialize()
    {
        using var connection = Open();
        StoreSchema.Ensure(connection, _databasePath);
        CreateTables(connection);
    }

    internal static void CreateTables(SqliteConnection connection)
    {
        using var cmd = connection.CreateCommand();
        // WAL is very likely already set by whichever store opened this file first; setting it again is
        // idempotent and keeps this store standing alone (a host may compose it without the other).
        cmd.CommandText =
            """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS memory_entries (
                id          INTEGER PRIMARY KEY AUTOINCREMENT,
                person      TEXT    NOT NULL,
                plugin    TEXT    NOT NULL,
                memory_key  TEXT    NOT NULL,
                kind        TEXT    NOT NULL,
                created_at  TEXT    NOT NULL,
                payload     TEXT    NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_memory_agent
                ON memory_entries (person, plugin, memory_key, id);
            -- The bytes of the files kept with an entry, one row per file; the entry's payload lists them.
            CREATE TABLE IF NOT EXISTS memory_files (
                person      TEXT    NOT NULL,
                plugin      TEXT    NOT NULL,
                memory_key  TEXT    NOT NULL,
                file_id     TEXT    NOT NULL,
                bytes       BLOB    NOT NULL,
                PRIMARY KEY (person, plugin, memory_key, file_id)
            );
            -- An entry's vector per embedding model, of the text hashed in text_hash; little-endian float32s.
            CREATE TABLE IF NOT EXISTS memory_vectors (
                person      TEXT    NOT NULL,
                plugin      TEXT    NOT NULL,
                memory_key  TEXT    NOT NULL,
                model       TEXT    NOT NULL,
                text_hash   TEXT    NOT NULL,
                vector      BLOB    NOT NULL,
                PRIMARY KEY (person, plugin, memory_key, model)
            );
            """;
        cmd.ExecuteNonQuery();
        CreateSearch(connection);
    }

    /// <summary>The full-text index of what stands: one row per standing entry, its summary and body searched.</summary>
    private static void CreateSearch(SqliteConnection connection)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            CREATE VIRTUAL TABLE IF NOT EXISTS memory_search USING fts5(
                summary, body,
                person UNINDEXED, plugin UNINDEXED, memory_key UNINDEXED,
                tokenize = 'unicode61 remove_diacritics 2'
            );
            """;
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Builds the full-text index for a file written before memory was searched: every entry that stands is indexed as it
    /// stands. Runs inside the caller's transaction.
    /// </summary>
    internal static void MigrateToSearch(SqliteConnection connection)
    {
        CreateSearch(connection);
        using var select = connection.CreateCommand();
        select.CommandText =
            """
            SELECT person, plugin, memory_key, kind, payload FROM (
                SELECT person, plugin, memory_key, kind, payload,
                       ROW_NUMBER() OVER (
                           PARTITION BY person, plugin, memory_key
                           ORDER BY created_at DESC, id DESC) AS rn
                FROM memory_entries
            ) WHERE rn = 1 AND kind = 'write';
            """;
        var standing = new List<(string Person, string Plugin, string Key, MemoryPayload Payload)>();
        using (var reader = select.ExecuteReader())
        {
            while (reader.Read())
            {
                if (ReadPayload(reader.GetString(4)) is { } payload)
                    standing.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), payload));
            }
        }

        foreach (var (person, plugin, key, payload) in standing.Where(s => s.Payload.Knowledge is not { Draft: true }))
            Index(connection, person, plugin, key, payload.Summary, payload.Private ? string.Empty : payload.Body);
    }

    /// <summary>
    /// Moves a file written before memory was per agent: every key stood once per person, whichever agent wrote it, and a
    /// forgetting recorded no agent. The log is append-only and stays whole; what is added is a tombstone, under each agent
    /// whose own latest entry is a write, for every key whose standing line was another agent's or was forgotten, so
    /// exactly the lines that stood before stand after, each under the agent that wrote it. Runs inside the caller's
    /// transaction.
    /// </summary>
    internal static void MigrateToPerAgent(SqliteConnection connection)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            DROP INDEX IF EXISTS ix_memory_person;
            CREATE INDEX IF NOT EXISTS ix_memory_agent ON memory_entries (person, plugin, memory_key, id);

            INSERT INTO memory_entries (person, plugin, memory_key, kind, created_at, payload)
            SELECT w.person, w.plugin, w.memory_key, 'forgotten', top.created_at, ''
            FROM memory_entries w
            JOIN memory_entries top
              ON top.person = w.person AND top.memory_key = w.memory_key
             AND top.id = (SELECT t.id FROM memory_entries t
                           WHERE t.person = w.person AND t.memory_key = w.memory_key
                           ORDER BY t.created_at DESC, t.id DESC LIMIT 1)
            WHERE w.kind = 'write'
              AND w.id = (SELECT o.id FROM memory_entries o
                          WHERE o.person = w.person AND o.memory_key = w.memory_key AND o.plugin = w.plugin AND o.plugin <> ''
                          ORDER BY o.created_at DESC, o.id DESC LIMIT 1)
              AND (top.kind = 'forgotten' OR top.plugin <> w.plugin);
            """;
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// The row that stands for each of an agent's keys of a person: the newest entry per key by the writer's clock
    /// (<c>created_at</c>, then the row id), whatever its kind. A tombstone winning is how a forgotten memory disappears
    /// without anything being removed, and a write winning over a tombstone is how re-remembering
    /// works — one ordering, both behaviours. Expects a <c>$person</c> parameter.
    /// </summary>
    private const string StandingSql =
        """
        SELECT m.memory_key, m.kind, m.created_at, m.payload, m.plugin,
               ROW_NUMBER() OVER (
                   PARTITION BY m.memory_key
                   ORDER BY m.created_at DESC, m.id DESC) AS rn
        FROM memory_entries m
        WHERE m.person = $person AND m.plugin = $agent
        """;

    // The store's work is synchronous, so a call completes before it returns. A failure is carried on
    // the returned task, as an async method would carry it, rather than thrown at the call site.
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

    public Task<IReadOnlyList<MemoryRecord>> ListAsync(string person, string agent, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => List(person, agent));

    public Task<MemoryRecord?> GetAsync(string person, string agent, string key, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => Get(person, agent, key));

    public Task<bool> WriteAsync(string person, MemoryRecord memory, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => Write(person, memory, null));

    public Task<bool> WriteWithFilesAsync(
        string person, MemoryRecord memory, IReadOnlyDictionary<string, byte[]> files, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => Write(person, memory, files));

    public Task<byte[]?> ReadFileAsync(string person, string agent, string key, string fileId, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => ReadFile(person, agent, key, fileId));

    public Task<bool> ForgetAsync(string person, string agent, string key, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => Forget(person, agent, key));

    public Task<IReadOnlyList<MemoryMatch>> SearchAsync(
        string person, string agent, string query, int limit, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => Search(person, agent, query, limit));

    public Task<int> CountAsync(string person, string agent, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => Count(person, agent));

    public Task<IReadOnlyList<(string Person, string Agent)>> OwnersAsync(CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, Owners);

    public Task<IReadOnlyList<MemoryVector>> VectorsAsync(string person, string agent, string model, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => Vectors(person, agent, model));

    public Task<bool> SetVectorAsync(string person, string agent, MemoryVector vector, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => SetVector(person, agent, vector));

    private IReadOnlyList<MemoryVector> Vectors(string person, string agent, string model)
    {
        if (string.IsNullOrEmpty(person) || string.IsNullOrEmpty(agent) || string.IsNullOrEmpty(model))
            return [];

        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            SELECT memory_key, text_hash, vector FROM memory_vectors
            WHERE person = $person AND plugin = $agent AND model = $model;
            """;
        cmd.Parameters.AddWithValue("$person", person);
        cmd.Parameters.AddWithValue("$agent", agent);
        cmd.Parameters.AddWithValue("$model", model);
        var vectors = new List<MemoryVector>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var bytes = (byte[])reader.GetValue(2);
            var floats = new float[bytes.Length / sizeof(float)];
            for (var i = 0; i < floats.Length; i++)
                floats[i] = System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(i * sizeof(float)));
            vectors.Add(new MemoryVector(reader.GetString(0), model, reader.GetString(1), floats));
        }

        return vectors;
    }

    private bool SetVector(string person, string agent, MemoryVector vector)
    {
        if (string.IsNullOrEmpty(person) || string.IsNullOrEmpty(agent) || string.IsNullOrEmpty(vector.Model))
            return false;

        lock (_writeGate)
        {
            if (Get(person, agent, vector.Key) is null)
                return false;

            var bytes = new byte[vector.Vector.Length * sizeof(float)];
            for (var i = 0; i < vector.Vector.Length; i++)
                System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * sizeof(float)), vector.Vector[i]);
            using var connection = Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText =
                """
                INSERT INTO memory_vectors (person, plugin, memory_key, model, text_hash, vector)
                VALUES ($person, $agent, $key, $model, $hash, $vector)
                ON CONFLICT (person, plugin, memory_key, model) DO UPDATE SET text_hash = $hash, vector = $vector;
                """;
            cmd.Parameters.AddWithValue("$person", person);
            cmd.Parameters.AddWithValue("$agent", agent);
            cmd.Parameters.AddWithValue("$key", vector.Key);
            cmd.Parameters.AddWithValue("$model", vector.Model);
            cmd.Parameters.AddWithValue("$hash", vector.TextHash);
            cmd.Parameters.AddWithValue("$vector", bytes);
            cmd.ExecuteNonQuery();
            return true;
        }
    }

    private static void DeleteVectors(SqliteConnection connection, string person, string plugin, string key)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM memory_vectors WHERE person = $person AND plugin = $plugin AND memory_key = $key;";
        cmd.Parameters.AddWithValue("$person", person);
        cmd.Parameters.AddWithValue("$plugin", plugin);
        cmd.Parameters.AddWithValue("$key", key);
        cmd.ExecuteNonQuery();
    }

    private IReadOnlyList<MemoryRecord> List(string person, string agent)
    {
        if (string.IsNullOrEmpty(person) || string.IsNullOrEmpty(agent))
            return [];

        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            $"""
             SELECT memory_key, kind, created_at, payload, plugin FROM (
                 {StandingSql}
             ) WHERE rn = 1 AND kind = $write
             ORDER BY created_at DESC, memory_key;
             """;
        cmd.Parameters.AddWithValue("$person", person);
        cmd.Parameters.AddWithValue("$agent", agent);
        cmd.Parameters.AddWithValue("$write", KindWrite);

        var memories = new List<MemoryRecord>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (Read(reader.GetString(0), reader.GetString(2), reader.GetString(3), reader.GetString(4)) is { } memory)
                memories.Add(memory);
        }

        return memories;
    }

    private MemoryRecord? Get(string person, string agent, string key)
    {
        if (string.IsNullOrEmpty(person) || string.IsNullOrEmpty(agent) || string.IsNullOrEmpty(key))
            return null;

        using var connection = Open();
        using var cmd = connection.CreateCommand();
        // Newest first and take one: the top row is what stands, and a tombstone on top means nothing
        // does. Reading only the newest is why forgetting never has to find the writes it hides.
        cmd.CommandText =
            """
            SELECT m.kind, m.created_at, m.payload, m.plugin FROM memory_entries m
            WHERE m.person = $person AND m.plugin = $agent AND m.memory_key = $key
            ORDER BY m.created_at DESC, m.id DESC LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$person", person);
        cmd.Parameters.AddWithValue("$agent", agent);
        cmd.Parameters.AddWithValue("$key", key);

        using var reader = cmd.ExecuteReader();
        if (!reader.Read() || reader.GetString(0) != KindWrite)
            return null;

        return Read(key, reader.GetString(1), reader.GetString(2), reader.GetString(3));
    }

    private bool Write(string person, MemoryRecord memory, IReadOnlyDictionary<string, byte[]>? files)
    {
        if (string.IsNullOrEmpty(person) || string.IsNullOrEmpty(memory.Key))
            return false;

        if (string.IsNullOrWhiteSpace(memory.Plugin))
            throw new ArgumentException("A memory records the agent that made it.", nameof(memory));

        lock (_writeGate)
        {
            // A write that names no files keeps the ones the entry has; one that brings files replaces them.
            var kept = files is null && memory.Files is null ? Get(person, memory.Plugin, memory.Key)?.Files : memory.Files;
            using var connection = Open();
            InTransaction(connection, () =>
            {
                // A private entry's text is sealed, and what the key held in clear before leaves the log as forgetting erases it.
                if (memory.Private)
                {
                    Erase(connection, person, memory.Plugin, memory.Key);
                    DeleteVectors(connection, person, memory.Plugin, memory.Key);
                }
                Insert(connection, person, memory.Plugin, memory.Key, KindWrite, memory.WrittenAt,
                    JsonSerializer.Serialize(
                        new MemoryPayload(
                            memory.Summary, memory.Private ? string.Empty : memory.Body, memory.Origin, memory.Source, memory.Until,
                            !memory.Always, kept, memory.Hash, memory.ReadAt, memory.Private, memory.Private ? memory.Sealed : null,
                            memory.ProposedDay, memory.Kept, memory.Knowledge),
                        StoreJsonContext.Default.MemoryPayload));
                if (files is not null)
                {
                    DeleteFiles(connection, person, memory.Plugin, memory.Key);
                    foreach (var file in memory.Files ?? [])
                    {
                        if (files.TryGetValue(file.Id, out var bytes))
                            InsertFile(connection, person, memory.Plugin, memory.Key, file.Id, bytes);
                    }
                }

                // A draft of the agent's knowledge is kept and listed but never searched: it enters the index when it is confirmed.
                Unindex(connection, person, memory.Plugin, memory.Key);
                if (memory.Knowledge is not { Draft: true })
                    Index(connection, person, memory.Plugin, memory.Key, memory.Summary, memory.Private ? string.Empty : memory.Body);
            });
            return true;
        }
    }

    private bool Forget(string person, string agent, string key)
    {
        if (string.IsNullOrEmpty(person) || string.IsNullOrEmpty(agent) || string.IsNullOrEmpty(key))
            return false;

        lock (_writeGate)
        {
            // Nothing standing is reported rather than tombstoned. An append here would be a marker
            // hiding nothing, and the caller needs the false to say which keys do exist instead of
            // reporting a success that changed nothing.
            if (Get(person, agent, key) is null)
                return false;

            using var connection = Open();
            InTransaction(connection, () =>
            {
                // What the key was ever written with is erased in place; the tombstone appended after it is what stands.
                Erase(connection, person, agent, key);
                Insert(connection, person, agent, key, KindForgotten, _clock.GetUtcNow(), string.Empty);
                Unindex(connection, person, agent, key);
                DeleteFiles(connection, person, agent, key);
                DeleteVectors(connection, person, agent, key);
            });
            return true;
        }
    }

    /// <summary>Erases in place every text the key was written with, leaving each row's kind and time.</summary>
    private static void Erase(SqliteConnection connection, string person, string agent, string key)
    {
        using var erase = connection.CreateCommand();
        erase.CommandText =
            """
            UPDATE memory_entries SET payload = ''
            WHERE person = $person AND plugin = $agent AND memory_key = $key;
            """;
        erase.Parameters.AddWithValue("$person", person);
        erase.Parameters.AddWithValue("$agent", agent);
        erase.Parameters.AddWithValue("$key", key);
        erase.ExecuteNonQuery();
    }

    private IReadOnlyList<(string Person, string Agent)> Owners()
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT DISTINCT person, plugin FROM memory_entries;";
        var owners = new List<(string, string)>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            owners.Add((reader.GetString(0), reader.GetString(1)));
        return owners;
    }

    private int Count(string person, string agent)
    {
        if (string.IsNullOrEmpty(person) || string.IsNullOrEmpty(agent))
            return 0;

        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            $"""
             SELECT COUNT(*) FROM (
                 {StandingSql}
             ) WHERE rn = 1 AND kind = $write;
             """;
        cmd.Parameters.AddWithValue("$person", person);
        cmd.Parameters.AddWithValue("$agent", agent);
        cmd.Parameters.AddWithValue("$write", KindWrite);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    /// <summary>
    /// Rebuilds a record from a stored write. A payload that will not deserialize answers null rather
    /// than throwing: one unreadable row must not take out the listing that carries every other
    /// memory the person has.
    /// </summary>
    private static MemoryRecord? Read(string key, string createdAt, string payload, string plugin)
    {
        if (ReadPayload(payload) is not { } stored)
            return null;

        var writtenAt = DateTimeOffset.TryParse(createdAt, out var parsed) ? parsed : DateTimeOffset.MinValue;
        return new MemoryRecord(
            key, stored.Summary, stored.Body, writtenAt, stored.Origin, plugin, stored.Source, stored.Until, !stored.WhenNeeded,
            stored.Files, stored.Hash, stored.ReadAt)
        {
            Private = stored.Private,
            Sealed = stored.Sealed,
            ProposedDay = stored.ProposedDay,
            Kept = stored.Kept,
            Knowledge = stored.Knowledge,
        };
    }

    private static MemoryPayload? ReadPayload(string payload)
    {
        try
        {
            return JsonSerializer.Deserialize(payload, StoreJsonContext.Default.MemoryPayload);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void Insert(
        SqliteConnection connection, string person, string plugin, string key, string kind, DateTimeOffset createdAt, string payload)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            INSERT INTO memory_entries (person, plugin, memory_key, kind, created_at, payload)
            VALUES ($person, $plugin, $key, $kind, $createdAt, $payload);
            """;
        cmd.Parameters.AddWithValue("$person", person);
        cmd.Parameters.AddWithValue("$plugin", plugin);
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$kind", kind);
        cmd.Parameters.AddWithValue("$createdAt", createdAt.ToUniversalTime().ToString("O"));
        cmd.Parameters.AddWithValue("$payload", payload);
        cmd.ExecuteNonQuery();
    }

    private static void Index(SqliteConnection connection, string person, string plugin, string key, string summary, string body)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            INSERT INTO memory_search (summary, body, person, plugin, memory_key)
            VALUES ($summary, $body, $person, $plugin, $key);
            """;
        cmd.Parameters.AddWithValue("$summary", summary);
        cmd.Parameters.AddWithValue("$body", body);
        cmd.Parameters.AddWithValue("$person", person);
        cmd.Parameters.AddWithValue("$plugin", plugin);
        cmd.Parameters.AddWithValue("$key", key);
        cmd.ExecuteNonQuery();
    }

    private byte[]? ReadFile(string person, string agent, string key, string fileId)
    {
        if (Get(person, agent, key) is not { Files: { } files } || files.All(f => f.Id != fileId))
            return null;

        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            SELECT bytes FROM memory_files
            WHERE person = $person AND plugin = $plugin AND memory_key = $key AND file_id = $file;
            """;
        cmd.Parameters.AddWithValue("$person", person);
        cmd.Parameters.AddWithValue("$plugin", agent);
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$file", fileId);
        return cmd.ExecuteScalar() as byte[];
    }

    private static void InsertFile(SqliteConnection connection, string person, string plugin, string key, string fileId, byte[] bytes)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            INSERT INTO memory_files (person, plugin, memory_key, file_id, bytes)
            VALUES ($person, $plugin, $key, $file, $bytes);
            """;
        cmd.Parameters.AddWithValue("$person", person);
        cmd.Parameters.AddWithValue("$plugin", plugin);
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$file", fileId);
        cmd.Parameters.AddWithValue("$bytes", bytes);
        cmd.ExecuteNonQuery();
    }

    private static void DeleteFiles(SqliteConnection connection, string person, string plugin, string key)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM memory_files WHERE person = $person AND plugin = $plugin AND memory_key = $key;";
        cmd.Parameters.AddWithValue("$person", person);
        cmd.Parameters.AddWithValue("$plugin", plugin);
        cmd.Parameters.AddWithValue("$key", key);
        cmd.ExecuteNonQuery();
    }

    private static void Unindex(SqliteConnection connection, string person, string plugin, string key)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM memory_search WHERE person = $person AND plugin = $plugin AND memory_key = $key;";
        cmd.Parameters.AddWithValue("$person", person);
        cmd.Parameters.AddWithValue("$plugin", plugin);
        cmd.Parameters.AddWithValue("$key", key);
        cmd.ExecuteNonQuery();
    }

    private IReadOnlyList<MemoryMatch> Search(string person, string agent, string query, int limit)
    {
        if (string.IsNullOrEmpty(person) || string.IsNullOrEmpty(agent) || limit <= 0 || MatchExpression(query) is not { } match)
            return [];

        using var connection = Open();
        using var cmd = connection.CreateCommand();
        // The excerpt is taken from whichever column matched best; bm25 ranks the matches.
        cmd.CommandText =
            """
            SELECT memory_key, snippet(memory_search, -1, '', '', '…', 24)
            FROM memory_search
            WHERE memory_search MATCH $match AND person = $person AND plugin = $agent
            ORDER BY bm25(memory_search)
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$match", match);
        cmd.Parameters.AddWithValue("$person", person);
        cmd.Parameters.AddWithValue("$agent", agent);
        cmd.Parameters.AddWithValue("$limit", limit);

        var found = new List<(string Key, string Excerpt)>();
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
                found.Add((reader.GetString(0), reader.GetString(1)));
        }

        var matches = new List<MemoryMatch>(found.Count);
        foreach (var (key, excerpt) in found)
        {
            if (Get(person, agent, key) is { } memory)
                matches.Add(new MemoryMatch(memory, excerpt));
        }

        return matches;
    }

    /// <summary>
    /// The FTS5 expression for a query: each word of it, as letters and digits, quoted and matched as a prefix, any one
    /// of them enough, so the ranking rather than an exact phrase decides. A word of one character is left out while a
    /// longer one stands, since as a prefix it matches nearly everything (the <c>s</c> of "Lucia's"). Null when the
    /// query holds no word.
    /// </summary>
    internal static string? MatchExpression(string? query)
    {
        var words = new List<string>();
        var word = new System.Text.StringBuilder();
        foreach (var c in (query ?? string.Empty) + " ")
        {
            if (char.IsLetterOrDigit(c))
            {
                word.Append(c);
                continue;
            }

            if (word.Length > 0)
            {
                words.Add(word.ToString());
                word.Clear();
            }
        }

        if (words.Any(w => w.Length > 1))
            words.RemoveAll(w => w.Length == 1);
        return words.Count == 0 ? null : string.Join(" OR ", words.Distinct(StringComparer.OrdinalIgnoreCase).Select(w => $"\"{w}\"*"));
    }

    // The log, its erasure and the index change together or not at all.
    private static void InTransaction(SqliteConnection connection, Action work)
    {
        Execute(connection, "BEGIN IMMEDIATE;");
        try
        {
            work();
            Execute(connection, "COMMIT;");
        }
        catch
        {
            Execute(connection, "ROLLBACK;");
            throw;
        }
    }

    private static void Execute(SqliteConnection connection, string sql)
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
}
