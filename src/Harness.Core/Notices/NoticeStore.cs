using System.Globalization;
using System.Text.Json;

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Llm.Conversation;

namespace TheKrystalShip.Harness.Notices;

/// <summary>
/// The notices the harness owes people, in SQLite (<c>notices</c>) in the conversation store's database file. A row is made
/// when the harness owes something, and stands until it is told or settled; told and settled rows are kept for
/// <see cref="Retention"/>, then dropped. A notice is the contract's <see cref="Notice"/>, stored whole beside the columns
/// the queries use.
/// </summary>
internal sealed class NoticeStore
{
    /// <summary>How long a notice that was told or settled is kept.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(30);

    private readonly string _connectionString;
    private readonly Lock _write = new();

    public NoticeStore(HarnessState state)
    {
        var path = state.DatabasePath;
        Directory.CreateDirectory(state.Directory);

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            DefaultTimeout = 5,
        }.ToString();

        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS notices (
                plugin          TEXT    NOT NULL,
                id              TEXT    NOT NULL,
                subject         TEXT    NOT NULL,
                kind            TEXT    NOT NULL,
                conversation_id TEXT    NOT NULL,
                turn_id         TEXT    NOT NULL,
                body            TEXT    NOT NULL,
                created_at      TEXT    NOT NULL,
                not_before      TEXT,
                announced       INTEGER NOT NULL DEFAULT 0,
                told_at         TEXT,
                settled_at      TEXT,
                PRIMARY KEY (plugin, id)
            );
            CREATE INDEX IF NOT EXISTS ix_notices_person ON notices (plugin, subject, created_at);
            CREATE INDEX IF NOT EXISTS ix_notices_conversation ON notices (plugin, subject, conversation_id);
            """;
        cmd.ExecuteNonQuery();
    }

    /// <summary>Keeps <paramref name="notice"/>; false when the plugin already holds one under its id.</summary>
    public bool Add(Notice notice, bool announced)
    {
        lock (_write)
        {
            using var connection = Open();
            Drop(connection, notice.CreatedAt - Retention);
            using var cmd = connection.CreateCommand();
            cmd.CommandText =
                """
                INSERT OR IGNORE INTO notices (plugin, id, subject, kind, conversation_id, turn_id, body, created_at, not_before, announced)
                VALUES ($plugin, $id, $subject, $kind, $cid, $turn, $body, $at, $before, $announced);
                """;
            cmd.Parameters.AddWithValue("$plugin", notice.Agent);
            cmd.Parameters.AddWithValue("$id", notice.Id);
            cmd.Parameters.AddWithValue("$subject", notice.Subject);
            cmd.Parameters.AddWithValue("$kind", notice.Kind);
            cmd.Parameters.AddWithValue("$cid", notice.ConversationId);
            cmd.Parameters.AddWithValue("$turn", notice.TurnId);
            cmd.Parameters.AddWithValue("$body", JsonSerializer.Serialize(notice, AgentContractsJsonContext.Default.Notice));
            cmd.Parameters.AddWithValue("$at", Text(notice.CreatedAt));
            cmd.Parameters.AddWithValue("$before", notice.NotBefore is { } before ? Text(before) : DBNull.Value);
            cmd.Parameters.AddWithValue("$announced", announced ? 1 : 0);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    /// <summary>The person's notices that are neither told nor settled and may be told at <paramref name="now"/>, oldest first.</summary>
    public IReadOnlyList<Notice> Due(string plugin, string subject, DateTimeOffset now)
    {
        using var connection = Open();
        return Read(
            connection,
            "plugin = $plugin AND subject = $subject AND told_at IS NULL AND settled_at IS NULL AND (not_before IS NULL OR not_before <= $now)",
            ("$plugin", plugin), ("$subject", subject), ("$now", Text(now)));
    }

    /// <summary>The person's notices of <paramref name="kind"/> that are neither told nor settled, due or not, oldest first.</summary>
    public IReadOnlyList<Notice> Standing(string plugin, string subject, string kind)
    {
        using var connection = Open();
        return Read(
            connection,
            "plugin = $plugin AND subject = $subject AND kind = $kind AND told_at IS NULL AND settled_at IS NULL",
            ("$plugin", plugin), ("$subject", subject), ("$kind", kind));
    }

    /// <summary>
    /// The notices that are due at <paramref name="now"/> and whose <c>notice.due</c> frame has not been published, which
    /// are marked published as they are returned.
    /// </summary>
    public IReadOnlyList<Notice> TakeUnannounced(DateTimeOffset now)
    {
        lock (_write)
        {
            using var connection = Open();
            var due = Read(
                connection,
                "announced = 0 AND told_at IS NULL AND settled_at IS NULL AND (not_before IS NULL OR not_before <= $now)",
                ("$now", Text(now)));
            foreach (var notice in due)
                Set(connection, "announced = 1", notice.Agent, notice.Id);
            return due;
        }
    }

    /// <summary>The earliest time a notice that has not been announced, told or settled becomes due; null when there is none.</summary>
    public DateTimeOffset? NextDue()
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            "SELECT MIN(not_before) FROM notices WHERE announced = 0 AND told_at IS NULL AND settled_at IS NULL AND not_before IS NOT NULL;";
        return cmd.ExecuteScalar() is string next ? DateTimeOffset.Parse(next, CultureInfo.InvariantCulture) : null;
    }

    /// <summary>Records the notice as told at <paramref name="at"/>; false when the plugin holds no such notice for the person.</summary>
    public bool Told(string plugin, string subject, string id, DateTimeOffset at)
    {
        lock (_write)
        {
            using var connection = Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText =
                "UPDATE notices SET told_at = COALESCE(told_at, $at) WHERE plugin = $plugin AND subject = $subject AND id = $id;";
            cmd.Parameters.AddWithValue("$at", Text(at));
            cmd.Parameters.AddWithValue("$plugin", plugin);
            cmd.Parameters.AddWithValue("$subject", subject);
            cmd.Parameters.AddWithValue("$id", id);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    /// <summary>Settles the notice <paramref name="id"/> of the plugin, if it stands.</summary>
    public void SettleOne(string plugin, string id, DateTimeOffset at) =>
        Settle("plugin = $plugin AND id = $id", at, ("$plugin", plugin), ("$id", id));

    /// <summary>
    /// Settles the person's reminders of the memory entry <paramref name="key"/> that were not told, in the transaction
    /// <paramref name="connection"/> is in: the entry goes with them.
    /// </summary>
    public void SettleReminders(SqliteConnection connection, string plugin, string subject, string key, DateTimeOffset at)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            UPDATE notices SET settled_at = $at
            WHERE plugin = $plugin AND subject = $subject AND kind = $kind AND told_at IS NULL AND settled_at IS NULL
              AND json_extract(body, '$.reminder.key') = $key;
            """;
        cmd.Parameters.AddWithValue("$at", Text(at));
        cmd.Parameters.AddWithValue("$plugin", plugin);
        cmd.Parameters.AddWithValue("$subject", subject);
        cmd.Parameters.AddWithValue("$kind", NoticeKinds.Reminder);
        cmd.Parameters.AddWithValue("$key", key);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Settles the plugin's notices of a person's conversation that stand.</summary>
    public void SettleConversation(string plugin, string subject, string conversationId, DateTimeOffset at) =>
        Settle(
            "plugin = $plugin AND subject = $subject AND conversation_id = $cid", at,
            ("$plugin", plugin), ("$subject", subject), ("$cid", conversationId));

    /// <summary>Settles every ask that stands: the turns that put them ended with the process that ran them.</summary>
    public void SettleAsks(DateTimeOffset at) => Settle("kind = $kind", at, ("$kind", NoticeKinds.Ask));

    private void Settle(string where, DateTimeOffset at, params (string Name, object Value)[] values)
    {
        lock (_write)
        {
            using var connection = Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = $"UPDATE notices SET settled_at = $at WHERE settled_at IS NULL AND {where};";
            cmd.Parameters.AddWithValue("$at", Text(at));
            foreach (var (name, value) in values)
                cmd.Parameters.AddWithValue(name, value);
            cmd.ExecuteNonQuery();
        }
    }

    private static void Set(SqliteConnection connection, string assignment, string plugin, string id)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"UPDATE notices SET {assignment} WHERE plugin = $plugin AND id = $id;";
        cmd.Parameters.AddWithValue("$plugin", plugin);
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }

    private static void Drop(SqliteConnection connection, DateTimeOffset before)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM notices WHERE COALESCE(told_at, settled_at) IS NOT NULL AND COALESCE(told_at, settled_at) < $before;";
        cmd.Parameters.AddWithValue("$before", Text(before));
        cmd.ExecuteNonQuery();
    }

    private static List<Notice> Read(SqliteConnection connection, string where, params (string Name, object Value)[] values)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT body FROM notices WHERE {where} ORDER BY created_at, rowid;";
        foreach (var (name, value) in values)
            cmd.Parameters.AddWithValue(name, value);

        var notices = new List<Notice>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            if (JsonSerializer.Deserialize(reader.GetString(0), AgentContractsJsonContext.Default.Notice) is { } notice)
                notices.Add(notice);
        return notices;
    }

    // One fixed UTC form, so the stored times order as text.
    private static string Text(DateTimeOffset at) => at.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }
}
