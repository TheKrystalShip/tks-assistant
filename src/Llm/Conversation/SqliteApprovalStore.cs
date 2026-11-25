using System.Security.Cryptography;
using System.Text;

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Conversation;

/// <summary>
/// A person's saved approvals in SQLite (<c>approval_entries</c>), in the conversation store's database file: an
/// append-only log of grants and removals per (plugin, person, permission, pattern), resolved newest-wins per key
/// as the memory store's entries are. Granting appends a <c>granted</c> entry with the ask's title; removing
/// appends a <c>removed</c> entry; granting again after a removal appends a new <c>granted</c> entry. A key
/// whose newest entry is <c>removed</c> is no approval. Nothing is updated or deleted in place.
/// <para>
/// An approval's id is derived from its plugin, permission and pattern alone, so the same approval has the same id
/// on every side of a person. A file holding the row table <c>permission_approvals</c> is carried into the log when
/// the store opens: each row becomes a <c>granted</c> entry with its time and title, and the table is dropped, in
/// one transaction. Writes are serialised through a process lock, as the other stores' are.
/// </para>
/// </summary>
public sealed class SqliteApprovalStore : IApprovalStore
{
    private const string KindGranted = "granted";
    private const string KindRemoved = "removed";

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
        CreateTables(connection);
        CarryRowsIntoLog(connection);
    }

    internal static void CreateTables(SqliteConnection connection)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS approval_entries (
                id          INTEGER PRIMARY KEY AUTOINCREMENT,
                person      TEXT    NOT NULL,
                plugin      TEXT    NOT NULL,
                permission  TEXT    NOT NULL,
                pattern     TEXT    NOT NULL,
                kind        TEXT    NOT NULL,
                title       TEXT    NOT NULL,
                created_at  TEXT    NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_approval_key
                ON approval_entries (plugin, person, permission, pattern, id);
            """;
        cmd.ExecuteNonQuery();
        SyncHashes.CreateTable(connection);
    }

    // A file holding the row table has its approvals moved into the log and the table dropped, under one write
    // lock on the file, so a second opener finds the table gone and a process that dies midway leaves it whole.
    private static void CarryRowsIntoLog(SqliteConnection connection)
    {
        if (!HasRowTable(connection))
            return;

        Run(connection, "BEGIN IMMEDIATE");
        try
        {
            if (HasRowTable(connection))
            {
                Run(connection,
                    """
                    INSERT INTO approval_entries (person, plugin, permission, pattern, kind, title, created_at)
                    SELECT person, plugin, permission, pattern, 'granted', title, created_at
                    FROM permission_approvals ORDER BY created_at, rowid
                    """);
                Run(connection, "DROP TABLE permission_approvals");
            }
            Run(connection, "COMMIT");
        }
        catch
        {
            Run(connection, "ROLLBACK");
            throw;
        }
    }

    private static bool HasRowTable(SqliteConnection connection)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'permission_approvals'";
        return Convert.ToInt32(cmd.ExecuteScalar()) > 0;
    }

    private static void Run(SqliteConnection connection, string sql)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    /// <summary>The approval id of a key: the same on every side, whoever the person is called there.</summary>
    internal static string IdOf(string plugin, string permission, string pattern)
    {
        var key = string.Join('\0', plugin, permission, pattern);
        return "apr_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)).AsSpan(0, 16));
    }

    public Task<IReadOnlyList<Approval>> ListAsync(string plugin, string person, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () =>
        {
            using var connection = Open();
            return Standing(connection, plugin, person);
        });

    public Task<Approval> SaveAsync(
        string plugin, string person, string permission, string pattern, string title, DateTimeOffset at,
        CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () =>
        {
            lock (_writeGate)
            {
                using var connection = Open();
                var id = IdOf(plugin, permission, pattern);
                var held = Standing(connection, plugin, person).FirstOrDefault(a => a.Id == id);
                if (held is not null)
                    return held;

                Append(connection, plugin, person, permission, pattern, KindGranted, title, at);
                return new Approval(id, permission, pattern, title, at);
            }
        });

    public Task<bool> RemoveAsync(string plugin, string person, string id, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () =>
        {
            lock (_writeGate)
            {
                using var connection = Open();
                var held = Standing(connection, plugin, person).FirstOrDefault(a => a.Id == id);
                if (held is null)
                    return false;

                Append(connection, plugin, person, held.Permission, held.Pattern, KindRemoved, held.Title, DateTimeOffset.UtcNow);
                return true;
            }
        });

    // The newest entry per key by the writer's clock (then the entry's hash), kept when it is a grant, newest grant first.
    private static IReadOnlyList<Approval> Standing(SqliteConnection connection, string plugin, string person)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            SELECT permission, pattern, kind, title, created_at FROM (
                SELECT e.permission, e.pattern, e.kind, e.title, e.created_at,
                       ROW_NUMBER() OVER (
                           PARTITION BY e.permission, e.pattern
                           ORDER BY e.created_at DESC, COALESCE(h.hash, '') DESC, e.id DESC) AS rn
                FROM approval_entries e
                LEFT JOIN sync_hashes h ON h.store = 'approval' AND h.row_id = e.id
                WHERE e.plugin = $plugin AND e.person = $person
            ) WHERE rn = 1 AND kind = 'granted'
            ORDER BY created_at DESC, permission, pattern
            """;
        cmd.Parameters.AddWithValue("$plugin", plugin);
        cmd.Parameters.AddWithValue("$person", person);
        using var reader = cmd.ExecuteReader();
        var approvals = new List<Approval>();
        while (reader.Read())
        {
            var permission = reader.GetString(0);
            var pattern = reader.GetString(1);
            approvals.Add(new Approval(
                IdOf(plugin, permission, pattern), permission, pattern, reader.GetString(3),
                DateTimeOffset.Parse(reader.GetString(4), System.Globalization.CultureInfo.InvariantCulture)));
        }
        return approvals;
    }

    private static void Append(
        SqliteConnection connection, string plugin, string person, string permission, string pattern,
        string kind, string title, DateTimeOffset at)
    {
        using var insert = connection.CreateCommand();
        insert.CommandText =
            """
            INSERT INTO approval_entries (person, plugin, permission, pattern, kind, title, created_at)
            VALUES ($person, $plugin, $permission, $pattern, $kind, $title, $at);
            SELECT last_insert_rowid();
            """;
        insert.Parameters.AddWithValue("$person", person);
        insert.Parameters.AddWithValue("$plugin", plugin);
        insert.Parameters.AddWithValue("$permission", permission);
        insert.Parameters.AddWithValue("$pattern", pattern);
        insert.Parameters.AddWithValue("$kind", kind);
        insert.Parameters.AddWithValue("$title", title);
        var text = at.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        insert.Parameters.AddWithValue("$at", text);
        var id = Convert.ToInt64(insert.ExecuteScalar());
        SyncHashes.RecordWritten(connection, SyncHash.ApprovalTag, id, () => SyncHash.Approval(plugin, permission, pattern, kind, text));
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
}
