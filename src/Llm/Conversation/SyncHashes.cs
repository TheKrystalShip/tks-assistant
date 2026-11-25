using Microsoft.Data.Sqlite;

namespace TheKrystalShip.Llm.Conversation;

/// <summary>
/// The hashes of the stores' entries, kept in a table of their own (<c>sync_hashes</c>: store, row id, hash) beside
/// the stores. A hash is a function of the entry's columns, so the table is an index: an entry without a row is
/// hashed when it is next read, and a row is never read for anything the stores' own queries decide except the
/// tie of two entries written at the same instant.
/// </summary>
internal static class SyncHashes
{
    public static void CreateTable(SqliteConnection connection)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            CREATE TABLE IF NOT EXISTS sync_hashes (
                store   TEXT    NOT NULL,
                row_id  INTEGER NOT NULL,
                hash    TEXT    NOT NULL,
                PRIMARY KEY (store, row_id)
            ) WITHOUT ROWID;
            CREATE INDEX IF NOT EXISTS ix_sync_hashes_hash ON sync_hashes (store, hash);
            """;
        cmd.ExecuteNonQuery();
    }

    public static string? Get(SqliteConnection connection, string store, long rowId)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT hash FROM sync_hashes WHERE store = $store AND row_id = $row;";
        cmd.Parameters.AddWithValue("$store", store);
        cmd.Parameters.AddWithValue("$row", rowId);
        return cmd.ExecuteScalar() as string;
    }

    public static void Put(SqliteConnection connection, string store, long rowId, string hash)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "INSERT OR IGNORE INTO sync_hashes (store, row_id, hash) VALUES ($store, $row, $hash);";
        cmd.Parameters.AddWithValue("$store", store);
        cmd.Parameters.AddWithValue("$row", rowId);
        cmd.Parameters.AddWithValue("$hash", hash);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Keeps several hashes in one transaction.</summary>
    public static void PutAll(SqliteConnection connection, IReadOnlyList<(string Store, long Row, string Hash)> hashes)
    {
        using (var begin = connection.CreateCommand())
        {
            begin.CommandText = "BEGIN IMMEDIATE";
            begin.ExecuteNonQuery();
        }

        try
        {
            foreach (var (store, row, hash) in hashes)
                Put(connection, store, row, hash);
            using var commit = connection.CreateCommand();
            commit.CommandText = "COMMIT";
            commit.ExecuteNonQuery();
        }
        catch
        {
            using var rollback = connection.CreateCommand();
            rollback.CommandText = "ROLLBACK";
            rollback.ExecuteNonQuery();
            throw;
        }
    }

    /// <summary>The row of <paramref name="store"/> that holds <paramref name="hash"/>, restricted by <paramref name="where"/> on <paramref name="table"/>.</summary>
    public static long? Find(SqliteConnection connection, string store, string hash, string table, string where, Action<SqliteCommand> bind)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            $"SELECT h.row_id FROM sync_hashes h JOIN {table} e ON e.id = h.row_id WHERE h.store = $store AND h.hash = $hash AND {where} LIMIT 1;";
        cmd.Parameters.AddWithValue("$store", store);
        cmd.Parameters.AddWithValue("$hash", hash);
        bind(cmd);
        return cmd.ExecuteScalar() is long row ? row : null;
    }

    /// <summary>
    /// Records the hash of a row just written; a failure to hash leaves the row to the next read, which hashes it
    /// from the same columns.
    /// </summary>
    public static void Record(Action record)
    {
        try
        {
            record();
        }
        catch (Exception ex) when (ex is SqliteException or System.Text.Json.JsonException)
        {
            // The hash is a function of the row; the next read of it computes it again.
        }
    }

    public static void RecordWritten(SqliteConnection connection, string store, long rowId, Func<string?> hash) =>
        Record(() =>
        {
            if (hash() is { } value)
                Put(connection, store, rowId, value);
        });
}
