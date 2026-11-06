using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Conversation;

/// <summary>
/// The pictures the harness draws, in the database file the conversation and memory stores share. A
/// picture's bytes are read when they are wanted and never held. Writes are serialised through a process
/// lock, and the work is synchronous: the async methods complete before they return and honour only a
/// cancellation requested before the call.
/// </summary>
public sealed class SqliteImageStore : IImageStore
{
    private readonly string _connectionString;
    private readonly object _writeGate = new();

    public SqliteImageStore(IOptions<ConversationOptions> conversation)
    {
        var path = SqliteConversationStore.DatabasePathOf(conversation.Value);
        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            DefaultTimeout = 5,
        }.ToString();

        using var connection = Open();
        StoreSchema.Ensure(connection, path);
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS images (
                plugin          TEXT    NOT NULL,
                id              TEXT    NOT NULL,
                owner           TEXT    NOT NULL,
                conversation_id TEXT    NOT NULL,
                job             TEXT    NOT NULL,
                state           TEXT    NOT NULL,
                mime            TEXT    NOT NULL,
                size            INTEGER NOT NULL,
                created_at      TEXT    NOT NULL,
                bytes           BLOB    NOT NULL,
                PRIMARY KEY (plugin, id)
            );
            CREATE INDEX IF NOT EXISTS ix_images_conversation
                ON images (plugin, owner, conversation_id, created_at);
            CREATE INDEX IF NOT EXISTS ix_images_undecided
                ON images (created_at) WHERE state = 'undecided';
            """;
        cmd.ExecuteNonQuery();
    }

    public Task SaveAsync(
        string plugin, string owner, string conversationId, string id, string job, string mimeType, byte[] bytes,
        DateTimeOffset createdAt, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () =>
        {
            lock (_writeGate)
            {
                using var connection = Open();
                using var cmd = connection.CreateCommand();
                cmd.CommandText =
                    """
                    INSERT INTO images (plugin, id, owner, conversation_id, job, state, mime, size, created_at, bytes)
                    VALUES ($plugin, $id, $owner, $cid, $job, $state, $mime, $size, $createdAt, $bytes);
                    """;
                cmd.Parameters.AddWithValue("$plugin", Required(plugin));
                cmd.Parameters.AddWithValue("$id", id);
                cmd.Parameters.AddWithValue("$owner", owner);
                cmd.Parameters.AddWithValue("$cid", conversationId);
                cmd.Parameters.AddWithValue("$job", job);
                cmd.Parameters.AddWithValue("$state", ImageDecisions.Undecided);
                cmd.Parameters.AddWithValue("$mime", mimeType);
                cmd.Parameters.AddWithValue("$size", bytes.Length);
                cmd.Parameters.AddWithValue("$createdAt", createdAt.ToUniversalTime().ToString("O"));
                cmd.Parameters.AddWithValue("$bytes", bytes);
                cmd.ExecuteNonQuery();
            }
        });

    public Task<StoredImage?> GetAsync(string plugin, string id, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => Read(Required(plugin), "id = $id", c => c.Parameters.AddWithValue("$id", id)).FirstOrDefault());

    public Task<IReadOnlyList<StoredImage>> ListAsync(
        string plugin, string owner, string conversationId, CancellationToken cancellationToken = default) =>
        Complete<IReadOnlyList<StoredImage>>(cancellationToken, () => Read(
            Required(plugin), "owner = $owner AND conversation_id = $cid ORDER BY created_at, id",
            c =>
            {
                c.Parameters.AddWithValue("$owner", owner);
                c.Parameters.AddWithValue("$cid", conversationId);
            }));

    public Task<bool> KeepAsync(string plugin, string owner, string id, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => Change(
            Required(plugin), owner, id, $"UPDATE images SET state = '{ImageDecisions.Kept}'"));

    public Task<bool> DiscardAsync(string plugin, string owner, string id, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => Change(Required(plugin), owner, id, "DELETE FROM images"));

    public Task<IReadOnlyList<RemovedImage>> RemoveUndecidedBeforeAsync(
        DateTimeOffset before, CancellationToken cancellationToken = default) =>
        Complete<IReadOnlyList<RemovedImage>>(cancellationToken, () =>
        {
            lock (_writeGate)
            {
                using var connection = Open();
                using var transaction = connection.BeginTransaction();
                var removed = new List<RemovedImage>();
                using (var select = connection.CreateCommand())
                {
                    select.Transaction = transaction;
                    select.CommandText =
                        "SELECT plugin, owner, conversation_id, id FROM images WHERE state = 'undecided' AND created_at < $before;";
                    select.Parameters.AddWithValue("$before", before.ToUniversalTime().ToString("O"));
                    using var reader = select.ExecuteReader();
                    while (reader.Read())
                        removed.Add(new RemovedImage(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
                }

                using (var delete = connection.CreateCommand())
                {
                    delete.Transaction = transaction;
                    delete.CommandText = "DELETE FROM images WHERE state = 'undecided' AND created_at < $before;";
                    delete.Parameters.AddWithValue("$before", before.ToUniversalTime().ToString("O"));
                    delete.ExecuteNonQuery();
                }

                transaction.Commit();
                return removed;
            }
        });

    // One statement against one picture of one owner, so a person can act on no picture but their own.
    private bool Change(string plugin, string owner, string id, string statement)
    {
        lock (_writeGate)
        {
            using var connection = Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = statement + " WHERE plugin = $plugin AND owner = $owner AND id = $id;";
            cmd.Parameters.AddWithValue("$plugin", plugin);
            cmd.Parameters.AddWithValue("$owner", owner);
            cmd.Parameters.AddWithValue("$id", id);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    // Metadata only; the bytes come from a second read when the caller asks for them.
    private List<StoredImage> Read(string plugin, string where, Action<SqliteCommand> bind)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            "SELECT id, owner, conversation_id, job, state, created_at, mime, size FROM images WHERE plugin = $plugin AND "
            + where + ";";
        cmd.Parameters.AddWithValue("$plugin", plugin);
        bind(cmd);

        var found = new List<StoredImage>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var id = reader.GetString(0);
            found.Add(new StoredImage(
                id, reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                DateTimeOffset.Parse(reader.GetString(5), System.Globalization.CultureInfo.InvariantCulture),
                reader.GetString(6), reader.GetInt64(7), () => ReadBytes(plugin, id)));
        }

        return found;
    }

    // A picture's bytes, read each time they are wanted; an empty array stands for one that is gone.
    private byte[] ReadBytes(string plugin, string id)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT bytes FROM images WHERE plugin = $plugin AND id = $id;";
        cmd.Parameters.AddWithValue("$plugin", plugin);
        cmd.Parameters.AddWithValue("$id", id);
        return cmd.ExecuteScalar() as byte[] ?? [];
    }

    private static string Required(string plugin) =>
        string.IsNullOrWhiteSpace(plugin)
            ? throw new ArgumentException("A picture needs the plugin it belongs to.", nameof(plugin))
            : plugin;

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

    private static Task Complete(CancellationToken cancellationToken, Action work) =>
        Complete<bool>(cancellationToken, () =>
        {
            work();
            return true;
        });

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }
}
