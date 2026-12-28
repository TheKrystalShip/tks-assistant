using Microsoft.Data.Sqlite;

namespace TheKrystalShip.Harness.Conversations;

/// <summary>The session another company's agent holds a conversation in.</summary>
/// <param name="Vendor">Whose it is.</param>
/// <param name="Session">The vendor's own id for it.</param>
/// <param name="Through">The conversation's last turn it holds (<c>conversation_entries.id</c>); 0 for none.</param>
internal sealed record OutsideSession(string Vendor, string Session, long Through);

/// <summary>
/// Which session of another company's agent belongs to a conversation, in the conversation store's database file. The vendor keeps
/// the session on this computer by itself, so its id is all that is kept here. The table is there on every host, whether or not
/// one answers, so that erasing a person finds it.
/// </summary>
internal sealed class OutsideSessions
{
    private readonly string _connectionString;

    public OutsideSessions(HarnessState state)
    {
        _connectionString = new SqliteConnectionStringBuilder { DataSource = state.DatabasePath, Mode = SqliteOpenMode.ReadWriteCreate, DefaultTimeout = 5 }.ToString();
        Directory.CreateDirectory(state.Directory);
        Run(
            """
            CREATE TABLE IF NOT EXISTS outside_sessions (
                plugin          TEXT    NOT NULL,
                conversation_id TEXT    NOT NULL,
                vendor          TEXT    NOT NULL,
                session         TEXT    NOT NULL,
                through         INTEGER NOT NULL,
                PRIMARY KEY (plugin, conversation_id)
            );
            """);
    }

    /// <summary>The conversation's session, by its store key; null when it has none.</summary>
    public OutsideSession? Of(string plugin, string conversation)
    {
        using var connection = Open();
        using var command = Command(connection, "SELECT vendor, session, through FROM outside_sessions WHERE plugin = $plugin AND conversation_id = $key", plugin, conversation);
        using var row = command.ExecuteReader();
        return row.Read() ? new OutsideSession(row.GetString(0), row.GetString(1), row.GetInt64(2)) : null;
    }

    public void Keep(string plugin, string conversation, OutsideSession session)
    {
        using var connection = Open();
        using var command = Command(connection,
            "INSERT INTO outside_sessions (plugin, conversation_id, vendor, session, through) VALUES ($plugin, $key, $vendor, $session, $through) "
            + "ON CONFLICT (plugin, conversation_id) DO UPDATE SET vendor = $vendor, session = $session, through = $through", plugin, conversation);
        command.Parameters.AddWithValue("$vendor", session.Vendor);
        command.Parameters.AddWithValue("$session", session.Session);
        command.Parameters.AddWithValue("$through", session.Through);
        command.ExecuteNonQuery();
    }

    public void Drop(string plugin, string conversation)
    {
        using var connection = Open();
        using var command = Command(connection, "DELETE FROM outside_sessions WHERE plugin = $plugin AND conversation_id = $key", plugin, conversation);
        command.ExecuteNonQuery();
    }

    private void Run(string sql)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static SqliteCommand Command(SqliteConnection connection, string sql, string plugin, string conversation)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$plugin", plugin);
        command.Parameters.AddWithValue("$key", conversation);
        return command;
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }
}
