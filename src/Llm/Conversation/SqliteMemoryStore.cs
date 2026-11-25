using System.Text.Json;

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Conversation;

/// <summary>
/// Durable memory in SQLite: an append-only log of writes and tombstones (<c>memory_entries</c>),
/// resolved latest-wins per <c>(person, key)</c>. Rewriting a memory appends; forgetting one appends;
/// nothing is ever updated or deleted in place, so the log keeps what a memory used to say.
/// <para>
/// A memory belongs to a person and is read by every plugin; the plugin that wrote it is recorded
/// on its entry and returned with it. The store shares the conversation store's database file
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

    // SQLite is single-writer; serialise writes so concurrent turns never hit "database is locked".
    private readonly object _writeGate = new();

    public SqliteMemoryStore(IOptions<ConversationOptions> conversation, IOptions<MemoryOptions> memory)
    {
        _options = memory.Value;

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
            CREATE INDEX IF NOT EXISTS ix_memory_person
                ON memory_entries (person, memory_key, id);
            """;
        cmd.ExecuteNonQuery();
        SyncHashes.CreateTable(connection);
    }

    /// <summary>
    /// The row that stands for each of a person's keys: the newest entry per key by the writer's clock
    /// (<c>created_at</c>, then the entry's hash, the same winner on every side that holds both), whatever its
    /// kind and whichever plugin wrote it. A tombstone winning is how a forgotten memory disappears
    /// without anything being removed, and a write winning over a tombstone is how re-remembering
    /// works — one ordering, both behaviours. Expects a <c>$person</c> parameter.
    /// </summary>
    private const string StandingSql =
        """
        SELECT m.memory_key, m.kind, m.created_at, m.payload, m.plugin,
               ROW_NUMBER() OVER (
                   PARTITION BY m.memory_key
                   ORDER BY m.created_at DESC, COALESCE(h.hash, '') DESC, m.id DESC) AS rn
        FROM memory_entries m
        LEFT JOIN sync_hashes h ON h.store = 'memory' AND h.row_id = m.id
        WHERE m.person = $person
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

    public Task<IReadOnlyList<MemoryRecord>> ListAsync(string person, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => List(person));

    public Task<MemoryRecord?> GetAsync(string person, string key, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => Get(person, key));

    public Task<bool> WriteAsync(string person, MemoryRecord memory, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => Write(person, memory));

    public Task<bool> ForgetAsync(string person, string key, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => Forget(person, key));

    public Task<int> CountAsync(string person, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => Count(person));

    private IReadOnlyList<MemoryRecord> List(string person)
    {
        if (string.IsNullOrEmpty(person))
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

    private MemoryRecord? Get(string person, string key)
    {
        if (string.IsNullOrEmpty(person) || string.IsNullOrEmpty(key))
            return null;

        using var connection = Open();
        using var cmd = connection.CreateCommand();
        // Newest first and take one: the top row is what stands, and a tombstone on top means nothing
        // does. Reading only the newest is why forgetting never has to find the writes it hides.
        cmd.CommandText =
            """
            SELECT m.kind, m.created_at, m.payload, m.plugin FROM memory_entries m
            LEFT JOIN sync_hashes h ON h.store = 'memory' AND h.row_id = m.id
            WHERE m.person = $person AND m.memory_key = $key
            ORDER BY m.created_at DESC, COALESCE(h.hash, '') DESC, m.id DESC LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$person", person);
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
            throw new ArgumentException("A memory records the plugin that made it.", nameof(memory));

        lock (_writeGate)
        {
            // The cap counts distinct standing keys, and a rewrite adds none — so it is allowed at the
            // cap. Refusing it would leave a full person unable to correct a memory that is wrong, which
            // is the one write you least want to block. Checked under the gate so two concurrent turns
            // cannot both find room for the last slot.
            if (Get(person, memory.Key) is null && Count(person) >= _options.MaxPerOwner)
                return false;

            Insert(person, memory.Plugin, memory.Key, KindWrite, memory.WrittenAt,
                JsonSerializer.Serialize(
                    new MemoryPayload(memory.Summary, memory.Body, memory.Origin), StoreJsonContext.Default.MemoryPayload));
            return true;
        }
    }

    private bool Forget(string person, string key)
    {
        if (string.IsNullOrEmpty(person) || string.IsNullOrEmpty(key))
            return false;

        lock (_writeGate)
        {
            // Nothing standing is reported rather than tombstoned. An append here would be a marker
            // hiding nothing, and the caller needs the false to say which keys do exist instead of
            // reporting a success that changed nothing.
            if (Get(person, key) is null)
                return false;

            Insert(person, string.Empty, key, KindForgotten, DateTimeOffset.UtcNow, string.Empty);
            return true;
        }
    }

    private int Count(string person)
    {
        if (string.IsNullOrEmpty(person))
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
        return new MemoryRecord(key, stored.Summary, stored.Body, writtenAt, stored.Origin, plugin);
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
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("$person", person);
        cmd.Parameters.AddWithValue("$plugin", plugin);
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$kind", kind);
        var at = createdAt.ToUniversalTime().ToString("O");
        cmd.Parameters.AddWithValue("$createdAt", at);
        cmd.Parameters.AddWithValue("$payload", payload);
        var id = Convert.ToInt64(cmd.ExecuteScalar());
        SyncHashes.RecordWritten(connection, SyncHash.MemoryTag, id, () => SyncHash.Memory(plugin, key, kind, at, payload));
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }
}
