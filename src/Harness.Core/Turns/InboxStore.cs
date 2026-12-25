using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Conversation;

namespace TheKrystalShip.Harness.Turns;

/// <summary>
/// One message a conversation's inbox holds, not yet delivered. <see cref="Request"/> is the turn request it came
/// with, serialized.
/// </summary>
internal sealed record InboxRow
{
    public required string Id { get; init; }
    public required string Plugin { get; init; }
    public required string Subject { get; init; }

    /// <summary>The conversation's store key (<see cref="Conversations.ConversationKeys"/>).</summary>
    public required string ConversationKey { get; init; }

    /// <summary>The plugin's id for the conversation.</summary>
    public required string ConversationId { get; init; }
    public required string MessageId { get; init; }
    public required string Delivery { get; init; }

    /// <summary>What the person wrote, with their answers rendered into it.</summary>
    public required string Text { get; init; }
    public required string DisplayName { get; init; }
    public required string ProfileHash { get; init; }
    public required int Attachments { get; init; }
    public required string Request { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>What put the row in the inbox when the person did not: a monitor's wake, whose turn runs unattended.</summary>
    public Agent.Contracts.InputSource? Source { get; init; }
}

/// <summary>
/// The inboxes of the plugins' conversations, in SQLite (<c>inbox_entries</c>) in the conversation store's database file,
/// as OpenCode's <c>session_inbox</c> is a table of pending input only: a row is deleted when it is delivered or
/// cancelled. A person's message id names one row, so a message sent twice is held once. The inbox is this
/// harness's alone.
/// </summary>
internal sealed class InboxStore
{
    private readonly string _connectionString;
    private readonly Lock _write = new();

    public InboxStore(HarnessState state)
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
            CREATE TABLE IF NOT EXISTS inbox_entries (
                seq              INTEGER PRIMARY KEY AUTOINCREMENT,
                id               TEXT    NOT NULL UNIQUE,
                plugin           TEXT    NOT NULL,
                subject          TEXT    NOT NULL,
                conversation_key TEXT    NOT NULL,
                conversation_id  TEXT    NOT NULL,
                message_id       TEXT    NOT NULL,
                delivery         TEXT    NOT NULL,
                text             TEXT    NOT NULL,
                display_name     TEXT    NOT NULL,
                profile_hash     TEXT    NOT NULL,
                attachments      INTEGER NOT NULL,
                request          TEXT    NOT NULL,
                created_at       TEXT    NOT NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS ix_inbox_message ON inbox_entries (plugin, subject, message_id);
            CREATE INDEX IF NOT EXISTS ix_inbox_conversation ON inbox_entries (plugin, conversation_key, seq);
            """;
        cmd.ExecuteNonQuery();

        // A file made before inputs had sources gains the column.
        using var columns = connection.CreateCommand();
        columns.CommandText = "SELECT COUNT(*) FROM pragma_table_info('inbox_entries') WHERE name = 'source';";
        if (Convert.ToInt64(columns.ExecuteScalar()) == 0)
        {
            using var add = connection.CreateCommand();
            add.CommandText = "ALTER TABLE inbox_entries ADD COLUMN source TEXT;";
            add.ExecuteNonQuery();
        }
    }

    private const string Columns =
        "id, plugin, subject, conversation_key, conversation_id, message_id, delivery, text, display_name, profile_hash, "
        + "attachments, request, created_at, source";

    /// <summary>Holds <paramref name="row"/>, or answers the row its message id already holds.</summary>
    public (InboxRow Row, bool Added) Add(InboxRow row)
    {
        lock (_write)
        {
            using var connection = Open();
            if (Find(connection, "plugin = $plugin AND subject = $subject AND message_id = $message",
                    ("$plugin", row.Plugin), ("$subject", row.Subject), ("$message", row.MessageId)) is { Count: > 0 } held)
                return (held[0], false);

            using var cmd = connection.CreateCommand();
            cmd.CommandText =
                $"INSERT INTO inbox_entries ({Columns}) VALUES ($id, $plugin, $subject, $key, $cid, $message, $delivery, "
                + "$text, $name, $hash, $attachments, $request, $at, $source);";
            cmd.Parameters.AddWithValue("$id", row.Id);
            cmd.Parameters.AddWithValue("$plugin", row.Plugin);
            cmd.Parameters.AddWithValue("$subject", row.Subject);
            cmd.Parameters.AddWithValue("$key", row.ConversationKey);
            cmd.Parameters.AddWithValue("$cid", row.ConversationId);
            cmd.Parameters.AddWithValue("$message", row.MessageId);
            cmd.Parameters.AddWithValue("$delivery", row.Delivery);
            cmd.Parameters.AddWithValue("$text", row.Text);
            cmd.Parameters.AddWithValue("$name", row.DisplayName);
            cmd.Parameters.AddWithValue("$hash", row.ProfileHash);
            cmd.Parameters.AddWithValue("$attachments", row.Attachments);
            cmd.Parameters.AddWithValue("$request", row.Request);
            cmd.Parameters.AddWithValue("$at", row.CreatedAt.ToString("O"));
            cmd.Parameters.AddWithValue("$source", row.Source is { } source
                ? JsonSerializer.Serialize(source, Agent.Contracts.AgentContractsJsonContext.Default.InputSource)
                : DBNull.Value);
            cmd.ExecuteNonQuery();
            return (row, true);
        }
    }

    /// <summary>The inbox of one conversation, oldest first.</summary>
    public IReadOnlyList<InboxRow> Of(string plugin, string conversationKey)
    {
        using var connection = Open();
        return Find(connection, "plugin = $plugin AND conversation_key = $key", ("$plugin", plugin), ("$key", conversationKey));
    }

    /// <summary>Every row of the plugin's inboxes, oldest first.</summary>
    public IReadOnlyList<InboxRow> All(string plugin)
    {
        using var connection = Open();
        return Find(connection, "plugin = $plugin", ("$plugin", plugin));
    }

    public InboxRow? Get(string plugin, string id)
    {
        using var connection = Open();
        return Find(connection, "plugin = $plugin AND id = $id", ("$plugin", plugin), ("$id", id)) is [var row] ? row : null;
    }

    /// <summary>Changes a row between steer and queue; false when the inbox no longer holds it.</summary>
    public bool SetDelivery(string plugin, string id, string delivery)
    {
        lock (_write)
        {
            using var connection = Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "UPDATE inbox_entries SET delivery = $delivery WHERE plugin = $plugin AND id = $id;";
            cmd.Parameters.AddWithValue("$delivery", delivery);
            cmd.Parameters.AddWithValue("$plugin", plugin);
            cmd.Parameters.AddWithValue("$id", id);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    /// <summary>Removes a row, delivered or cancelled; false when the inbox no longer holds it.</summary>
    public bool Remove(string plugin, string id)
    {
        lock (_write)
        {
            using var connection = Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "DELETE FROM inbox_entries WHERE plugin = $plugin AND id = $id;";
            cmd.Parameters.AddWithValue("$plugin", plugin);
            cmd.Parameters.AddWithValue("$id", id);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    /// <summary>Changes what a waiting input says; false when the inbox no longer holds it.</summary>
    public bool Rewrite(string plugin, string id, string text, string request, Agent.Contracts.InputSource source)
    {
        lock (_write)
        {
            using var connection = Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "UPDATE inbox_entries SET text = $text, request = $request, source = $source WHERE plugin = $plugin AND id = $id;";
            cmd.Parameters.AddWithValue("$text", text);
            cmd.Parameters.AddWithValue("$request", request);
            cmd.Parameters.AddWithValue(
                "$source", JsonSerializer.Serialize(source, Agent.Contracts.AgentContractsJsonContext.Default.InputSource));
            cmd.Parameters.AddWithValue("$plugin", plugin);
            cmd.Parameters.AddWithValue("$id", id);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    /// <summary>
    /// Removes the inputs one turn starts on, all of them or, when the inbox no longer holds every one as it was read, none;
    /// answers whether it did.
    /// </summary>
    public bool Take(string plugin, IReadOnlyList<InboxRow> rows)
    {
        lock (_write)
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction();
            foreach (var row in rows)
            {
                using var cmd = connection.CreateCommand();
                cmd.Transaction = transaction;
                cmd.CommandText = "DELETE FROM inbox_entries WHERE plugin = $plugin AND id = $id AND text = $text;";
                cmd.Parameters.AddWithValue("$plugin", plugin);
                cmd.Parameters.AddWithValue("$id", row.Id);
                cmd.Parameters.AddWithValue("$text", row.Text);
                if (cmd.ExecuteNonQuery() == 0)
                    return false;
            }

            transaction.Commit();
            return true;
        }
    }

    /// <summary>Every sub-agent's report the inboxes hold, whichever the plugin, oldest first.</summary>
    public IReadOnlyList<InboxRow> Reports()
    {
        using var connection = Open();
        return Find(connection, "json_extract(source, '$.kind') = $kind", ("$kind", Agent.Contracts.InputSources.SubagentReport));
    }

    /// <summary>Takes a conversation's steers, oldest first: they are removed as they are answered.</summary>
    public IReadOnlyList<InboxRow> TakeSteers(string plugin, string conversationKey)
    {
        lock (_write)
        {
            using var connection = Open();
            var steers = Find(
                connection, "plugin = $plugin AND conversation_key = $key AND delivery = $steer",
                ("$plugin", plugin), ("$key", conversationKey), ("$steer", Agent.Contracts.InputDeliveries.Steer));
            foreach (var steer in steers)
            {
                using var cmd = connection.CreateCommand();
                cmd.CommandText = "DELETE FROM inbox_entries WHERE id = $id;";
                cmd.Parameters.AddWithValue("$id", steer.Id);
                cmd.ExecuteNonQuery();
            }

            return steers;
        }
    }

    /// <summary>Turns a conversation's steers into queued inputs: the turn they were for ended before it took them.</summary>
    public int QueueSteers(string plugin, string conversationKey)
    {
        lock (_write)
        {
            using var connection = Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText =
                "UPDATE inbox_entries SET delivery = $queue WHERE plugin = $plugin AND conversation_key = $key AND delivery = $steer;";
            cmd.Parameters.AddWithValue("$queue", Agent.Contracts.InputDeliveries.Queue);
            cmd.Parameters.AddWithValue("$steer", Agent.Contracts.InputDeliveries.Steer);
            cmd.Parameters.AddWithValue("$plugin", plugin);
            cmd.Parameters.AddWithValue("$key", conversationKey);
            return cmd.ExecuteNonQuery();
        }
    }

    private static List<InboxRow> Find(SqliteConnection connection, string where, params (string Name, object Value)[] values)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT {Columns} FROM inbox_entries WHERE {where} ORDER BY seq ASC;";
        foreach (var (name, value) in values)
            cmd.Parameters.AddWithValue(name, value);

        var rows = new List<InboxRow>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            rows.Add(new InboxRow
            {
                Id = reader.GetString(0),
                Plugin = reader.GetString(1),
                Subject = reader.GetString(2),
                ConversationKey = reader.GetString(3),
                ConversationId = reader.GetString(4),
                MessageId = reader.GetString(5),
                Delivery = reader.GetString(6),
                Text = reader.GetString(7),
                DisplayName = reader.GetString(8),
                ProfileHash = reader.GetString(9),
                Attachments = reader.GetInt32(10),
                Request = reader.GetString(11),
                CreatedAt = DateTimeOffset.Parse(reader.GetString(12), System.Globalization.CultureInfo.InvariantCulture),
                Source = reader.IsDBNull(13) ? null : Conversations.SourceShapes.Of(reader.GetString(13), reader.GetString(7)),
            });
        return rows;
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }
}
