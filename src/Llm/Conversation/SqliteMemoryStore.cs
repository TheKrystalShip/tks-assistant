using System.Globalization;
using System.Text.Json;

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Conversation;

/// <summary>
/// Durable memory in SQLite: a log of writes and tombstones (<c>memory_entries</c>), resolved latest-wins per
/// <c>(person, agent, key)</c>. Rewriting an entry appends, so the log keeps what it used to say; forgetting one erases
/// every text it was written with and appends a tombstone, so the log keeps only that the key was forgotten, and when.
/// What stands is searched through the host's index (<see cref="IMemoryIndex"/>), written in the same transaction as
/// each entry, so the log and the index never disagree.
/// <para>
/// An entry belongs to a person and to the agent that wrote it, which is the <c>plugin</c> column: the key and every read
/// are per agent, so one agent's entries are invisible to another. The store shares the conversation store's database
/// file (<see cref="ConversationOptions.DatabasePath"/>): one file holds this assistant's whole durable state. Each call
/// opens a pooled connection; writes are serialised through a process lock (SQLite is single-writer) while WAL lets reads
/// run concurrently. SQLite performs its work synchronously on the calling thread; the async methods complete before
/// they return and honour only a cancellation requested before the call.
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

    /// <summary>
    /// A memory that no longer held and was taken out with nobody asking: gone like a forgotten one, and what was said of it is not. Its
    /// tombstone keeps where its writes came from, for the day the person asks for it to be forgotten.
    /// </summary>
    private const string KindTidied = "tidied";

    private readonly string _connectionString;
    private readonly string _databasePath;
    private readonly TimeProvider _clock;
    private readonly IMemoryIndex _index;

    // SQLite is single-writer; serialise writes so concurrent turns never hit "database is locked".
    private readonly object _writeGate = new();

    public SqliteMemoryStore(IOptions<ConversationOptions> conversation, TimeProvider? clock = null, IMemoryIndex? index = null)
    {
        _clock = clock ?? TimeProvider.System;
        _index = index ?? NoMemoryIndex.Instance;

        // The same file as SqliteConversationStore's.
        _databasePath = ConversationDatabase.PathOf(conversation.Value);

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
            """;
        cmd.ExecuteNonQuery();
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

    public Task<bool> ForgetAsync(string person, string agent, string key, MemoryOrigin? asked = null, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => TakeOut(person, agent, key, KindForgotten, asked));

    public Task<bool> TidyAsync(string person, string agent, string key, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => TakeOut(person, agent, key, KindTidied));

    public Task<int> CountAsync(string person, string agent, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => Count(person, agent));

    public Task<IReadOnlyList<(string Person, string Agent)>> OwnersAsync(CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, Owners);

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
            var erased = false;
            using (_index.Hold())
            {
                _index.Prepare(connection);
                InTransaction(connection, transaction =>
                {
                    // A private entry's text is sealed, and what the key held in clear before leaves the log as forgetting erases it.
                    if (memory.Private)
                        _index.Left(
                            connection, transaction, person, memory.Plugin,
                            new MemoryLeft(memory.Key, Writes(connection, transaction, person, memory.Plugin, memory.Key), Forgotten: false)
                            {
                                Asked = new MemoryOrigin(memory.Origin, memory.Source),
                            });
                    if (memory.Private)
                        erased |= Erase(connection, transaction, person, memory.Plugin, memory.Key);
                    Insert(connection, transaction, person, memory.Plugin, memory.Key, KindWrite, memory.WrittenAt,
                        JsonSerializer.Serialize(
                            new MemoryPayload(
                                memory.Summary, memory.Private ? string.Empty : memory.Body, memory.Origin, memory.Source, memory.Until,
                                !memory.Always, kept, memory.Hash, memory.ReadAt, memory.Private, memory.Private ? memory.Sealed : null,
                                memory.ProposedDay, memory.Kept, memory.Knowledge, memory.Page),
                            StoreJsonContext.Default.MemoryPayload));
                    if (files is not null)
                    {
                        DeleteFiles(connection, transaction, person, memory.Plugin, memory.Key);
                        foreach (var file in memory.Files ?? [])
                        {
                            if (files.TryGetValue(file.Id, out var bytes))
                                InsertFile(connection, transaction, person, memory.Plugin, memory.Key, file.Id, bytes);
                        }
                    }

                    // The index is given what the log keeps: a private entry without its text.
                    erased |= _index.Write(connection, transaction, person, memory.Private ? memory with { Body = string.Empty } : memory);
                });
                if (erased)
                    _index.Checkpoint(connection);
            }

            return true;
        }
    }

    private bool TakeOut(string person, string agent, string key, string kind, MemoryOrigin? asked = null)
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
            using (_index.Hold())
            {
                _index.Prepare(connection);
                InTransaction(connection, transaction =>
                {
                    var writes = Writes(connection, transaction, person, agent, key);
                    if (kind == KindForgotten)
                        _index.Left(connection, transaction, person, agent, new MemoryLeft(key, writes, Forgotten: true) { Asked = asked });
                    // What the key was ever written with is erased in place; the tombstone appended after it is what stands.
                    Erase(connection, transaction, person, agent, key);
                    Insert(connection, transaction, person, agent, key, kind, _clock.GetUtcNow(),
                        kind == KindTidied ? JsonSerializer.Serialize(writes.ConvertAll(w => w.Origin), StoreJsonContext.Default.ListMemoryOrigin) : string.Empty);
                    DeleteFiles(connection, transaction, person, agent, key);
                    _index.Forget(connection, transaction, person, agent, key);
                });
                _index.Checkpoint(connection);
            }

            return true;
        }
    }

    /// <summary>
    /// The person's entries under the agent that were taken out with nobody asking (<see cref="TidyAsync"/>) and written no more, each with
    /// where its writes came from.
    /// </summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<MemoryOrigin>> Tidied(SqliteConnection connection, string person, string agent)
    {
        using var read = connection.CreateCommand();
        read.CommandText = $"SELECT memory_key, payload FROM ({StandingSql}) WHERE rn = 1 AND kind = $tidied;";
        read.Parameters.AddWithValue("$person", person);
        read.Parameters.AddWithValue("$agent", agent);
        read.Parameters.AddWithValue("$tidied", KindTidied);
        var tidied = new Dictionary<string, IReadOnlyList<MemoryOrigin>>(StringComparer.Ordinal);
        using var reader = read.ExecuteReader();
        while (reader.Read())
            tidied[reader.GetString(0)] = JsonSerializer.Deserialize(reader.GetString(1), StoreJsonContext.Default.ListMemoryOrigin) ?? [];
        return tidied;
    }

    public Task<IReadOnlyList<ReviewedMemory>> ForgetTidiedAsync(string person, string agent, string words, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () =>
        {
            lock (_writeGate)
                return _index.ForgetTidied(person, agent, words);
        });

    /// <summary>Has an entry that was taken out with nobody asking count as one the person had forgotten.</summary>
    public static void ForgetTidied(SqliteConnection connection, string person, string agent, string key)
    {
        using var forget = connection.CreateCommand();
        forget.CommandText =
            """
            UPDATE memory_entries SET kind = $forgotten, payload = ''
            WHERE person = $person AND plugin = $agent AND memory_key = $key AND kind = $tidied;
            """;
        forget.Parameters.AddWithValue("$person", person);
        forget.Parameters.AddWithValue("$agent", agent);
        forget.Parameters.AddWithValue("$key", key);
        forget.Parameters.AddWithValue("$tidied", KindTidied);
        forget.Parameters.AddWithValue("$forgotten", KindForgotten);
        forget.ExecuteNonQuery();
    }

    /// <summary>What the key was written with and has not been erased, the first write first.</summary>
    private static List<MemoryWritten> Writes(SqliteConnection connection, SqliteTransaction transaction, string person, string agent, string key)
    {
        using var read = Command(connection, transaction);
        read.CommandText =
            """
            SELECT payload FROM memory_entries
            WHERE person = $person AND plugin = $agent AND memory_key = $key AND kind = $write AND payload <> '' ORDER BY id;
            """;
        read.Parameters.AddWithValue("$person", person);
        read.Parameters.AddWithValue("$agent", agent);
        read.Parameters.AddWithValue("$key", key);
        read.Parameters.AddWithValue("$write", KindWrite);
        var writes = new List<MemoryWritten>();
        using var reader = read.ExecuteReader();
        while (reader.Read())
            writes.Add(WrittenAs(reader.GetString(0)));
        return writes;
    }

    /// <summary>
    /// The person's entries under the agent as they were written and have not been erased, by key, the first write of each first; of one key
    /// when <paramref name="only"/> names it.
    /// </summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<MemoryWritten>> Written(SqliteConnection connection, string person, string agent, string? only = null)
    {
        using var read = connection.CreateCommand();
        read.CommandText = "SELECT memory_key, payload FROM memory_entries WHERE person = $person AND plugin = $agent AND ($only IS NULL OR memory_key = $only) AND kind = $write AND payload <> '' ORDER BY id;";
        read.Parameters.AddWithValue("$only", (object?)only ?? DBNull.Value);
        read.Parameters.AddWithValue("$person", person);
        read.Parameters.AddWithValue("$agent", agent);
        read.Parameters.AddWithValue("$write", KindWrite);
        var written = new Dictionary<string, IReadOnlyList<MemoryWritten>>(StringComparer.Ordinal);
        using var reader = read.ExecuteReader();
        while (reader.Read())
        {
            if (!written.TryGetValue(reader.GetString(0), out var writes))
                written[reader.GetString(0)] = writes = new List<MemoryWritten>();
            ((List<MemoryWritten>)writes).Add(WrittenAs(reader.GetString(1)));
        }

        return written;
    }

    private static MemoryWritten WrittenAs(string payload) =>
        ReadPayload(payload) is { } stored
            ? new MemoryWritten(new MemoryOrigin(stored.Origin, stored.Source), $"{stored.Summary}\n{stored.Body}".Trim(), stored.Private)
            : new MemoryWritten(new MemoryOrigin(null, null), "", Private: false);

    /// <summary>
    /// The person's entries under the agent whose text is not to be read any more: each key that was forgotten, or that stands made private,
    /// with the last time either happened. A key written again after it was forgotten is among them: what it said before is as forgotten.
    /// </summary>
    public static IReadOnlyList<MemoryTaken> TakenOut(SqliteConnection connection, string person, string agent)
    {
        using var read = connection.CreateCommand();
        read.CommandText =
            $"""
             SELECT memory_key, MAX(created_at), MAX(kind = $write) FROM ({StandingSql})
             WHERE CASE WHEN kind = $forgotten THEN 1 WHEN rn = 1 AND kind = $write THEN json_extract(payload, '$.private') = 1 ELSE 0 END
             GROUP BY memory_key;
             """;
        read.Parameters.AddWithValue("$person", person);
        read.Parameters.AddWithValue("$agent", agent);
        read.Parameters.AddWithValue("$forgotten", KindForgotten);
        read.Parameters.AddWithValue("$write", KindWrite);
        var taken = new List<MemoryTaken>();
        using var reader = read.ExecuteReader();
        while (reader.Read())
            taken.Add(new MemoryTaken(reader.GetString(0), DateTimeOffset.Parse(reader.GetString(1), CultureInfo.InvariantCulture), Forgotten: reader.GetInt64(2) == 0));
        return taken;
    }

    /// <summary>
    /// Erases in place every text the key was written with, leaving each row's kind and time; whether there was any.
    /// </summary>
    private static bool Erase(SqliteConnection connection, SqliteTransaction transaction, string person, string agent, string key)
    {
        using var erase = Command(connection, transaction);
        erase.CommandText =
            """
            UPDATE memory_entries SET payload = ''
            WHERE person = $person AND plugin = $agent AND memory_key = $key;
            """;
        erase.Parameters.AddWithValue("$person", person);
        erase.Parameters.AddWithValue("$agent", agent);
        erase.Parameters.AddWithValue("$key", key);
        return erase.ExecuteNonQuery() > 0;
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
            Page = stored.Page,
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
        SqliteConnection connection, SqliteTransaction transaction, string person, string plugin, string key, string kind,
        DateTimeOffset createdAt, string payload)
    {
        using var cmd = Command(connection, transaction);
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

    private static void InsertFile(
        SqliteConnection connection, SqliteTransaction transaction, string person, string plugin, string key, string fileId, byte[] bytes)
    {
        using var cmd = Command(connection, transaction);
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

    private static void DeleteFiles(SqliteConnection connection, SqliteTransaction transaction, string person, string plugin, string key)
    {
        using var cmd = Command(connection, transaction);
        cmd.CommandText = "DELETE FROM memory_files WHERE person = $person AND plugin = $plugin AND memory_key = $key;";
        cmd.Parameters.AddWithValue("$person", person);
        cmd.Parameters.AddWithValue("$plugin", plugin);
        cmd.Parameters.AddWithValue("$key", key);
        cmd.ExecuteNonQuery();
    }

    // The log, its erasure and the index change together or not at all.
    private static void InTransaction(SqliteConnection connection, Action<SqliteTransaction> work)
    {
        using var transaction = connection.BeginTransaction(deferred: false);
        work(transaction);
        transaction.Commit();
    }

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction transaction)
    {
        var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        return cmd;
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }
}
