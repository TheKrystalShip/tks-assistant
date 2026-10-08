using Microsoft.Data.Sqlite;

namespace TheKrystalShip.Llm.Conversation;

/// <summary>
/// The version marker of the database file the conversation and memory stores share, and the check
/// that a file is one of theirs.
/// </summary>
/// <remarks>
/// The marker is SQLite's <c>user_version</c> pragma. A file that carries it is read as it stands. An
/// empty file is stamped with it. A file that holds either store's table but no marker was written by
/// a schema these stores do not read — a conversation there has no consumer, a memory no person — and
/// is refused with an error that says so rather than modified: nothing is migrated, and a store that
/// quietly rewrote a file it did not make would destroy the only copy of it.
/// </remarks>
internal static class StoreSchema
{
    /// <summary>The schema version these stores read and write.</summary>
    public const int Version = 2;

    public static void Ensure(SqliteConnection connection, string databasePath)
    {
        var found = ReadVersion(connection);
        if (found == Version)
            return;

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
