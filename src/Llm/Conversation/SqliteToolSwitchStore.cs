using System.Globalization;

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Conversation;

/// <summary>The operators' tool switches in SQLite, one row for each agent and tool, in the conversation store's database file.</summary>
public sealed class SqliteToolSwitchStore : IToolSwitchStore
{
    private readonly string _connectionString;
    private readonly Lock _gate = new();

    public SqliteToolSwitchStore(IOptions<ConversationOptions> conversation)
    {
        var path = string.IsNullOrWhiteSpace(conversation.Value.DatabasePath)
            ? Path.Combine(AppContext.BaseDirectory, "conversations.db")
            : conversation.Value.DatabasePath;
        if (Path.GetDirectoryName(Path.GetFullPath(path)) is { Length: > 0 } directory)
            Directory.CreateDirectory(directory);

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            DefaultTimeout = 5,
        }.ToString();

        using var connection = Open();
        StoreSchema.Ensure(connection, path);
        using var create = connection.CreateCommand();
        create.CommandText =
            """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS tool_switches (
                plugin  TEXT NOT NULL,
                tool    TEXT NOT NULL,
                is_on   INTEGER NOT NULL,
                by      TEXT NOT NULL,
                at      TEXT NOT NULL,
                PRIMARY KEY (plugin, tool)
            );
            """;
        create.ExecuteNonQuery();
    }

    public IReadOnlyList<ToolSwitchRecord> All()
    {
        lock (_gate)
        {
            using var connection = Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT plugin, tool, is_on, by, at FROM tool_switches ORDER BY plugin, tool;";
            var found = new List<ToolSwitchRecord>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                found.Add(new ToolSwitchRecord(
                    reader.GetString(0), reader.GetString(1), reader.GetInt64(2) != 0, reader.GetString(3),
                    DateTimeOffset.Parse(reader.GetString(4), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)));
            return found;
        }
    }

    public void Save(ToolSwitchRecord toolSwitch)
    {
        lock (_gate)
        {
            using var connection = Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText =
                """
                INSERT INTO tool_switches (plugin, tool, is_on, by, at) VALUES ($plugin, $tool, $on, $by, $at)
                ON CONFLICT (plugin, tool) DO UPDATE SET is_on = excluded.is_on, by = excluded.by, at = excluded.at;
                """;
            cmd.Parameters.AddWithValue("$plugin", toolSwitch.Plugin);
            cmd.Parameters.AddWithValue("$tool", toolSwitch.Tool);
            cmd.Parameters.AddWithValue("$on", toolSwitch.On ? 1 : 0);
            cmd.Parameters.AddWithValue("$by", toolSwitch.By);
            cmd.Parameters.AddWithValue("$at", toolSwitch.At.ToString("O", CultureInfo.InvariantCulture));
            cmd.ExecuteNonQuery();
        }
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }
}
