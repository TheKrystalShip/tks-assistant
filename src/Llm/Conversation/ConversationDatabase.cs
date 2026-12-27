using Microsoft.Data.Sqlite;

namespace TheKrystalShip.Llm.Conversation;

/// <summary>The database file the conversation and memory stores share, and whatever keeps its state beside them.</summary>
public static class ConversationDatabase
{
    /// <summary>
    /// The file <paramref name="options"/> names: a configured path, otherwise <c>conversations.db</c> beside the host's
    /// binary, so the stores always have a home.
    /// </summary>
    public static string PathOf(ConversationOptions options) =>
        string.IsNullOrWhiteSpace(options.DatabasePath)
            ? Path.Combine(AppContext.BaseDirectory, "conversations.db")
            : options.DatabasePath;

    /// <summary>The directory the database file is in: the host's state directory, where everything the harness keeps on disk lives.</summary>
    public static string StateDirectoryOf(ConversationOptions options) =>
        Path.GetDirectoryName(Path.GetFullPath(PathOf(options)))!;

    /// <summary>
    /// A connection to the file. What it frees it overwrites: a page that is split keeps the words of the rows that moved off it, and
    /// deleting those rows later no longer finds them there.
    /// </summary>
    public static SqliteConnection Open(string connectionString)
    {
        var connection = new SqliteConnection(connectionString);
        try
        {
            connection.Open();
            using var overwrites = new SqliteCommand("PRAGMA secure_delete = ON", connection);
            overwrites.ExecuteNonQuery();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }
}
