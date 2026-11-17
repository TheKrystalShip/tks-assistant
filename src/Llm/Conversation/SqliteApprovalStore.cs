using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Conversation;

/// <summary>
/// A person's saved approvals in SQLite (<c>permission_approvals</c>), in the conversation store's database
/// file: one row per allow rule an <c>always</c> saved, under the plugin it was given in. Saving the same
/// permission and pattern again keeps the one row. Removing one deletes it: an approval is a grant, and a
/// grant withdrawn leaves nothing to read back. Writes are serialised through a process lock, as the other
/// stores' are.
/// </summary>
public sealed class SqliteApprovalStore : IApprovalStore
{
    private readonly string _connectionString;
    private readonly string _databasePath;
    private readonly object _writeGate = new();

    public SqliteApprovalStore(IOptions<ConversationOptions> conversation)
    {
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

        using var connection = Open();
        StoreSchema.Ensure(connection, _databasePath);
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS permission_approvals (
                id          TEXT    PRIMARY KEY,
                plugin      TEXT    NOT NULL,
                person      TEXT    NOT NULL,
                permission  TEXT    NOT NULL,
                pattern     TEXT    NOT NULL,
                title       TEXT    NOT NULL,
                created_at  TEXT    NOT NULL,
                UNIQUE (plugin, person, permission, pattern)
            );
            """;
        cmd.ExecuteNonQuery();
    }

    public Task<IReadOnlyList<Approval>> ListAsync(string plugin, string person, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () =>
        {
            using var connection = Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText =
                """
                SELECT id, permission, pattern, title, created_at FROM permission_approvals
                WHERE plugin = $plugin AND person = $person
                ORDER BY created_at DESC, id
                """;
            cmd.Parameters.AddWithValue("$plugin", plugin);
            cmd.Parameters.AddWithValue("$person", person);
            using var reader = cmd.ExecuteReader();
            var approvals = new List<Approval>();
            while (reader.Read())
                approvals.Add(new Approval(
                    reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                    DateTimeOffset.Parse(reader.GetString(4), System.Globalization.CultureInfo.InvariantCulture)));
            return (IReadOnlyList<Approval>)approvals;
        });

    public Task<Approval> SaveAsync(
        string plugin, string person, string permission, string pattern, string title, DateTimeOffset at,
        CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () =>
        {
            lock (_writeGate)
            {
                using var connection = Open();
                using var insert = connection.CreateCommand();
                insert.CommandText =
                    """
                    INSERT INTO permission_approvals (id, plugin, person, permission, pattern, title, created_at)
                    VALUES ($id, $plugin, $person, $permission, $pattern, $title, $at)
                    ON CONFLICT (plugin, person, permission, pattern) DO NOTHING
                    """;
                insert.Parameters.AddWithValue("$id", "apr_" + Guid.NewGuid().ToString("N"));
                insert.Parameters.AddWithValue("$plugin", plugin);
                insert.Parameters.AddWithValue("$person", person);
                insert.Parameters.AddWithValue("$permission", permission);
                insert.Parameters.AddWithValue("$pattern", pattern);
                insert.Parameters.AddWithValue("$title", title);
                insert.Parameters.AddWithValue("$at", at.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
                insert.ExecuteNonQuery();

                using var read = connection.CreateCommand();
                read.CommandText =
                    """
                    SELECT id, title, created_at FROM permission_approvals
                    WHERE plugin = $plugin AND person = $person AND permission = $permission AND pattern = $pattern
                    """;
                read.Parameters.AddWithValue("$plugin", plugin);
                read.Parameters.AddWithValue("$person", person);
                read.Parameters.AddWithValue("$permission", permission);
                read.Parameters.AddWithValue("$pattern", pattern);
                using var reader = read.ExecuteReader();
                reader.Read();
                return new Approval(
                    reader.GetString(0), permission, pattern, reader.GetString(1),
                    DateTimeOffset.Parse(reader.GetString(2), System.Globalization.CultureInfo.InvariantCulture));
            }
        });

    public Task<bool> RemoveAsync(string plugin, string person, string id, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () =>
        {
            lock (_writeGate)
            {
                using var connection = Open();
                using var cmd = connection.CreateCommand();
                cmd.CommandText = "DELETE FROM permission_approvals WHERE id = $id AND plugin = $plugin AND person = $person";
                cmd.Parameters.AddWithValue("$id", id);
                cmd.Parameters.AddWithValue("$plugin", plugin);
                cmd.Parameters.AddWithValue("$person", person);
                return cmd.ExecuteNonQuery() > 0;
            }
        });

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
}
