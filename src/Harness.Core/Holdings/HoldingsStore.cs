using System.Globalization;

using Microsoft.Data.Sqlite;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Llm.Interfaces;

namespace TheKrystalShip.Harness.Holdings;

/// <summary>
/// What the harness keeps of a person under an agent, counted, and erased by <see cref="HoldingsList"/>: in one transaction, so
/// it is all gone or all there, with the bytes overwritten and carried out of the write-ahead log.
/// </summary>
internal sealed class HoldingsStore(HarnessState state, IMemoryIndex index, ITurnIndex past)
{
    private readonly string _connectionString = new SqliteConnectionStringBuilder { DataSource = state.DatabasePath, DefaultTimeout = 15 }.ToString();

    /// <summary>What is kept of the person. Conversations they deleted and the harness still keeps are not counted.</summary>
    /// <param name="listed">How many conversations their list shows.</param>
    public PersonHoldings Of(string plugin, string subject, int listed)
    {
        using var connection = Open();
        long Read(string sql) => Convert.ToInt64(Command(connection, null, sql, plugin, subject).ExecuteScalar(), CultureInfo.InvariantCulture);
        return new PersonHoldings
        {
            Conversations = listed,
            Attachments = (int)(Read("SELECT COUNT(*) FROM attachments WHERE plugin = $plugin AND owner = $scope AND conversation_id IS NOT NULL")
                + Read("SELECT COUNT(*) FROM images WHERE plugin = $plugin AND owner = $scope")),
            Memories = (int)Read(
                "SELECT COUNT(*) FROM (SELECT kind, ROW_NUMBER() OVER (PARTITION BY memory_key ORDER BY created_at DESC, id DESC) AS n "
                + "FROM memory_entries WHERE plugin = $plugin AND person = $subject) WHERE n = 1 AND kind = 'write'"),
            MemoryFiles = (int)Read("SELECT COUNT(*) FROM memory_files WHERE plugin = $plugin AND person = $subject"),
            Monitors = (int)Read("SELECT COUNT(*) FROM monitors WHERE plugin = $plugin AND subject = $subject AND json_extract(payload, '$.endedAt') IS NULL"),
            Bytes = Read("SELECT COALESCE(SUM(size), 0) FROM attachments WHERE plugin = $plugin AND owner = $scope")
                + Read("SELECT COALESCE(SUM(size), 0) FROM images WHERE plugin = $plugin AND owner = $scope")
                + Read("SELECT COALESCE(SUM(length(bytes)), 0) FROM memory_files WHERE plugin = $plugin AND person = $subject"),
        };
    }

    /// <summary>The conversation's sub-agents, by their ids.</summary>
    public IReadOnlyList<string> ChildrenOf(string plugin, string subject, string id)
    {
        using var connection = Open();
        using var children = Command(connection, null,
            "SELECT json_extract(payload, '$.childKey') FROM conversation_entries WHERE plugin = $plugin AND conversation_id = $key AND kind = 'subagent'",
            plugin, subject, id);
        return [.. Texts(children).Select(key => ConversationKeys.IdOf(subject, key))];
    }

    /// <summary>
    /// Erases conversations of the person's. One that a fork of theirs still reads keeps the turns the fork holds, out of
    /// the person's list, until the last such fork goes.
    /// </summary>
    public void EraseConversations(string plugin, string subject, IReadOnlyList<string> ids) => InTransaction((connection, transaction) =>
    {
        foreach (var id in ids)
            EraseConversation(connection, transaction, plugin, subject, id);
    });

    /// <summary>Erases everything of the person's under the agent.</summary>
    public void ErasePerson(string plugin, string subject) => InTransaction((connection, transaction) =>
    {
        List<string> remembered;
        using (var keys = Command(connection, transaction, "SELECT DISTINCT memory_key FROM memory_entries WHERE plugin = $plugin AND person = $subject", plugin, subject))
            remembered = Texts(keys);
        foreach (var key in remembered)
            index.Forget(connection, transaction, subject, plugin, key);
        past.Erased(connection, transaction, plugin, subject);
        foreach (var holding in HoldingsList.All)
            if (holding.Person is { } rows)
                Run(connection, transaction, $"DELETE FROM {holding.Table} WHERE {rows}", plugin, subject);
    });

    private void EraseConversation(SqliteConnection connection, SqliteTransaction transaction, string plugin, string subject, string id)
    {
        string? parent;
        using (var origin = Command(connection, transaction,
            "SELECT json_extract(payload, '$.parent') FROM conversation_entries WHERE plugin = $plugin AND conversation_id = $key AND kind = 'branched'", plugin, subject, id))
            parent = origin.ExecuteScalar() as string;

        // A fork nothing was said in is in no list of the person's, so nothing would ever take it, or what it holds of this one, away.
        List<string> unsaid;
        using (var empty = Command(connection, transaction,
            "SELECT f.conversation_id FROM conversation_entries f WHERE f.plugin = $plugin AND f.kind = 'branched' AND json_extract(f.payload, '$.parent') = $key "
            + "AND NOT EXISTS (SELECT 1 FROM conversation_entries o WHERE o.plugin = f.plugin AND (o.conversation_id = f.conversation_id AND o.kind IN ('turn', 'started') "
            + "OR o.kind = 'branched' AND json_extract(o.payload, '$.parent') = f.conversation_id))", plugin, subject, id))
            unsaid = Texts(empty);
        foreach (var fork in unsaid)
        {
            past.Deleted(connection, transaction, plugin, fork);
            foreach (var holding in HoldingsList.All)
                if (holding.Conversation is { } rows)
                    Run(connection, transaction, $"DELETE FROM {holding.Table} WHERE {rows}", plugin, subject, ConversationKeys.IdOf(subject, fork));
        }

        // What the search of the past conversations holds of it goes now, also while a fork keeps its turns.
        past.Deleted(connection, transaction, plugin, ConversationKeys.Of(subject, id));

        // The last turn a fork of it holds. A fork of a fork reads no further than the fork it came from.
        long? read;
        using (var forks = Command(connection, transaction,
            "SELECT MAX(COALESCE(json_extract(payload, '$.throughRecordId'), 0)) FROM conversation_entries WHERE plugin = $plugin AND kind = 'branched' AND json_extract(payload, '$.parent') = $key",
            plugin, subject, id))
            read = forks.ExecuteScalar() is long last and > 0 ? last : null;

        if (read is { } kept)
        {
            Run(connection, transaction, "DELETE FROM conversation_entries WHERE plugin = $plugin AND conversation_id = $key AND id > $kept", plugin, subject, id, kept);
            // A file goes unless a turn that stays names it.
            foreach (var table in (string[])["attachments", "images"])
                Run(connection, transaction,
                    $"DELETE FROM {table} WHERE plugin = $plugin AND conversation_id = $key AND NOT EXISTS (SELECT 1 FROM conversation_entries e WHERE e.plugin = $plugin AND e.conversation_id = $key AND instr(e.payload, {table}.id) > 0)",
                    plugin, subject, id);
            foreach (var holding in HoldingsList.All)
                if (holding is { Conversation: { } rows, Table: not ("conversation_entries" or "attachments" or "images") })
                    Run(connection, transaction, $"DELETE FROM {holding.Table} WHERE {rows}", plugin, subject, id);
            Run(connection, transaction,
                "INSERT INTO conversation_entries (plugin, conversation_id, kind, created_at, payload) VALUES ($plugin, $key, 'deleted', strftime('%Y-%m-%dT%H:%M:%fZ', 'now'), '{}')",
                plugin, subject, id);
            return;
        }

        foreach (var holding in HoldingsList.All)
            if (holding.Conversation is { } rows)
                Run(connection, transaction, $"DELETE FROM {holding.Table} WHERE {rows}", plugin, subject, id);

        // The conversation it was forked from may have stood for this fork alone.
        if (parent is null)
            return;
        using var waits = Command(connection, transaction,
            "SELECT kind FROM conversation_entries WHERE plugin = $plugin AND conversation_id = $key ORDER BY id DESC LIMIT 1", plugin, subject, ConversationKeys.IdOf(subject, parent));
        if (waits.ExecuteScalar() is "deleted")
            EraseConversation(connection, transaction, plugin, subject, ConversationKeys.IdOf(subject, parent));
    }

    private void InTransaction(Action<SqliteConnection, SqliteTransaction> work)
    {
        using var held = index.Hold();
        using var connection = Open();
        index.Prepare(connection);
        Run(connection, null, "PRAGMA secure_delete = ON", "", "");
        using (var transaction = connection.BeginTransaction(deferred: false))
        {
            work(connection, transaction);
            transaction.Commit();
        }

        Run(connection, null, "PRAGMA wal_checkpoint(TRUNCATE)", "", "");
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }

    private static List<string> Texts(SqliteCommand command)
    {
        using var reader = command.ExecuteReader();
        var texts = new List<string>();
        while (reader.Read())
            if (!reader.IsDBNull(0))
                texts.Add(reader.GetString(0));
        return texts;
    }

    private static void Run(SqliteConnection connection, SqliteTransaction? transaction, string sql, string plugin, string subject, string? id = null, long? kept = null)
    {
        using var command = Command(connection, transaction, sql, plugin, subject, id, kept);
        command.ExecuteNonQuery();
    }

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction, string sql, string plugin, string subject, string? id = null, long? kept = null)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in ((string, object?)[])
                 [
                     ("$plugin", plugin), ("$subject", subject), ("$scope", ConversationKeys.ScopeOf(subject)), ("$prefix", ConversationKeys.PrefixOf(subject)),
                     ("$id", id), ("$key", id is null ? null : ConversationKeys.Of(subject, id)), ("$kept", kept),
                 ])
            if (sql.Contains(name, StringComparison.Ordinal))
                command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }
}
