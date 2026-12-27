using Microsoft.Data.Sqlite;

namespace TheKrystalShip.Llm.Conversation;

/// <summary>
/// The version marker of the database file the conversation and memory stores share, and the check
/// that a file is one of theirs.
/// </summary>
/// <remarks>
/// The marker is SQLite's <c>user_version</c> pragma. A file that carries the current version is read as it
/// stands. An empty file is stamped with it. A file of one of the versions just before is brought forward a step at a
/// time, each in one transaction that only appends. A file that holds either store's table but no marker, or a version these stores do not know,
/// was written by a schema they do not read and is refused with an error that says so rather than modified: a
/// store that quietly rewrote a file it did not make would destroy the only copy of it.
/// </remarks>
internal static class StoreSchema
{
    /// <summary>The schema version these stores read and write.</summary>
    public const int Version = 4;

    // The version in which memory became per agent.
    private const int PerAgentMemory = 3;

    // The version in which memory became searched; the log itself is unchanged, and the host's index holds the search.
    private const int SearchedMemory = 4;

    public static void Ensure(SqliteConnection connection, string databasePath)
    {
        var found = ReadVersion(connection);
        if (found == Version)
            return;

        if (found is >= PerAgentMemory - 1 and < Version)
        {
            if (found == PerAgentMemory - 1)
                Migrate(connection, PerAgentMemory, SqliteMemoryStore.MigrateToPerAgent);
            Migrate(connection, SearchedMemory, _ => { });
            return;
        }

        if (found != 0)
            throw Refused(databasePath, $"it carries schema version {found} and these stores read version {Version}");

        using var probe = connection.CreateCommand();
        probe.CommandText =
            "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name IN ('conversation_entries', 'memory_entries');";
        if (Convert.ToInt32(probe.ExecuteScalar()) > 0)
            throw Refused(databasePath, "it holds conversations or memories written by an earlier schema");

        using var stamp = connection.CreateCommand();
        stamp.CommandText = $"PRAGMA user_version = {Version};";
        stamp.ExecuteNonQuery();
    }

    // Moves the file from the version before `to` to `to` in one transaction, which only appends to the log; a file that
    // has no memory table yet needs nothing moved. Another process that migrated first leaves the version past `to - 1`,
    // and then this one does nothing.
    private static void Migrate(SqliteConnection connection, int to, Action<SqliteConnection> move)
    {
        using var begin = connection.CreateCommand();
        begin.CommandText = "BEGIN IMMEDIATE;";
        begin.ExecuteNonQuery();
        try
        {
            if (ReadVersion(connection) == to - 1)
            {
                using var probe = connection.CreateCommand();
                probe.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'memory_entries';";
                if (Convert.ToInt32(probe.ExecuteScalar()) > 0)
                    move(connection);

                using var stamp = connection.CreateCommand();
                stamp.CommandText = $"PRAGMA user_version = {to};";
                stamp.ExecuteNonQuery();
            }

            using var commit = connection.CreateCommand();
            commit.CommandText = "COMMIT;";
            commit.ExecuteNonQuery();
        }
        catch
        {
            using var rollback = connection.CreateCommand();
            rollback.CommandText = "ROLLBACK;";
            rollback.ExecuteNonQuery();
            throw;
        }
    }

    private static int ReadVersion(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        return Convert.ToInt32(command.ExecuteScalar());
    }

    private static InvalidOperationException Refused(string databasePath, string reason) =>
        new($"The conversation database '{databasePath}' cannot be used: {reason}. Nothing is migrated; "
            + "archive the file and point Conversation:DatabasePath at a new one.");
}
