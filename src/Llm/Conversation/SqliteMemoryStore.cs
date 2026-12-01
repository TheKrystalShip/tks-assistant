using System.Text.Json;

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Conversation;

/// <summary>
/// Durable memory in SQLite: an append-only log of writes and tombstones (<c>memory_entries</c>),
/// resolved latest-wins per <c>(person, agent, key)</c>. Rewriting a memory appends; forgetting one appends;
/// nothing is ever updated or deleted in place, so the log keeps what a memory used to say.
/// <para>
/// A memory belongs to a person and to the agent that wrote it, which is the <c>plugin</c> column: the key, the
/// cap and every read are per agent, so one agent's lines are invisible to another. The store shares the conversation store's database file
/// (<see cref="ConversationOptions.DatabasePath"/>) — one file holds this assistant's whole durable
/// state, as it already does for the pending confirmations and the session registry. Each call opens a
/// pooled connection; writes are serialised through a process lock (SQLite is single-writer) while WAL
/// lets reads run concurrently. SQLite performs its work synchronously on the calling thread; the async
/// methods complete before they return and honour only a cancellation requested before the call.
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
    private readonly MemoryOptions _options;
    private readonly TimeProvider _clock;

    // SQLite is single-writer; serialise writes so concurrent turns never hit "database is locked".
    private readonly object _writeGate = new();

    public SqliteMemoryStore(IOptions<ConversationOptions> conversation, IOptions<MemoryOptions> memory, TimeProvider? clock = null)
    {
        _options = memory.Value;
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
        Complete(cancellationToken, () => Write(person, memory));

    public Task<bool> ForgetAsync(string person, string agent, string key, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => Forget(person, agent, key));

    public Task<int> CountAsync(string person, string agent, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => Count(person, agent));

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

    private bool Write(string person, MemoryRecord memory)
    {
        if (string.IsNullOrEmpty(person) || string.IsNullOrEmpty(memory.Key))
            return false;

        if (string.IsNullOrWhiteSpace(memory.Plugin))
            throw new ArgumentException("A memory records the agent that made it.", nameof(memory));

        lock (_writeGate)
        {
            // The cap counts the agent's distinct standing keys, and a rewrite adds none — so it is allowed at the
            // cap. Refusing it would leave a full person unable to correct a memory that is wrong, which
            // is the one write you least want to block. Checked under the gate so two concurrent turns
            // cannot both find room for the last slot.
            if (Get(person, memory.Plugin, memory.Key) is null && Count(person, memory.Plugin) >= _options.MaxPerOwner)
                return false;

            Insert(person, memory.Plugin, memory.Key, KindWrite, memory.WrittenAt,
                JsonSerializer.Serialize(
                    new MemoryPayload(memory.Summary, memory.Body, memory.Origin, memory.Source), StoreJsonContext.Default.MemoryPayload));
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

            Insert(person, agent, key, KindForgotten, _clock.GetUtcNow(), string.Empty);
            return true;
        }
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
        MemoryPayload? stored;
        try
        {
            stored = JsonSerializer.Deserialize(payload, StoreJsonContext.Default.MemoryPayload);
        }
        catch (JsonException)
        {
            return null;
        }

        if (stored is null)
            return null;

        var writtenAt = DateTimeOffset.TryParse(createdAt, out var parsed) ? parsed : DateTimeOffset.MinValue;
        return new MemoryRecord(key, stored.Summary, stored.Body, writtenAt, stored.Origin, plugin, stored.Source);
    }

    private void Insert(
        string person, string plugin, string key, string kind, DateTimeOffset createdAt, string payload)
    {
        using var connection = Open();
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

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }
}
