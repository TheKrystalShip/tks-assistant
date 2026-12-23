using System.Globalization;

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Conversation;

/// <summary>The operators' hooks and hook switches in SQLite, in the conversation store's database file.</summary>
public sealed class SqliteHookStore : IHookStore
{
    private readonly string _connectionString;
    private readonly Lock _gate = new();

    public SqliteHookStore(IOptions<ConversationOptions> conversation)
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
            CREATE TABLE IF NOT EXISTS hook_switches (
                plugin  TEXT NOT NULL,
                hook    TEXT NOT NULL,
                is_on   INTEGER NOT NULL,
                by      TEXT NOT NULL,
                at      TEXT NOT NULL,
                PRIMARY KEY (plugin, hook)
            );
            CREATE TABLE IF NOT EXISTS written_hooks (
                plugin      TEXT NOT NULL,
                name        TEXT NOT NULL,
                title       TEXT NOT NULL,
                point       TEXT NOT NULL,
                tool        TEXT,
                is_on       INTEGER NOT NULL,
                by          TEXT NOT NULL,
                at          TEXT NOT NULL,
                created_at  TEXT NOT NULL,
                PRIMARY KEY (plugin, name)
            );
            """;
        create.ExecuteNonQuery();
    }

    public IReadOnlyList<HookSwitchRecord> Switches() => Read(
        "SELECT plugin, hook, is_on, by, at FROM hook_switches ORDER BY plugin, hook;",
        r => new HookSwitchRecord(r.GetString(0), r.GetString(1), r.GetInt64(2) != 0, r.GetString(3), Time(r, 4)));

    public IReadOnlyList<WrittenHook> Written() => Read(
        "SELECT plugin, name, title, point, tool, is_on, by, at, created_at FROM written_hooks ORDER BY created_at, name;",
        r => new WrittenHook(
            r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), r.GetInt64(5) != 0, r.GetString(6),
            Time(r, 7), Time(r, 8)));

    public void Save(HookSwitchRecord hookSwitch) => Write(
        """
        INSERT INTO hook_switches (plugin, hook, is_on, by, at) VALUES ($plugin, $hook, $on, $by, $at)
        ON CONFLICT (plugin, hook) DO UPDATE SET is_on = excluded.is_on, by = excluded.by, at = excluded.at;
        """,
        ("$plugin", hookSwitch.Plugin), ("$hook", hookSwitch.Hook), ("$on", hookSwitch.On ? 1 : 0), ("$by", hookSwitch.By), ("$at", Text(hookSwitch.At)));

    public void Save(WrittenHook hook) => Write(
        """
        INSERT INTO written_hooks (plugin, name, title, point, tool, is_on, by, at, created_at)
        VALUES ($plugin, $name, $title, $point, $tool, $on, $by, $at, $created)
        ON CONFLICT (plugin, name) DO UPDATE SET title = excluded.title, point = excluded.point, tool = excluded.tool,
            is_on = excluded.is_on, by = excluded.by, at = excluded.at;
        """,
        ("$plugin", hook.Plugin), ("$name", hook.Name), ("$title", hook.Title), ("$point", hook.Point), ("$tool", (object?)hook.Tool ?? DBNull.Value),
        ("$on", hook.On ? 1 : 0), ("$by", hook.By), ("$at", Text(hook.At)), ("$created", Text(hook.CreatedAt)));

    public void Remove(string plugin, string name) =>
        Write("DELETE FROM written_hooks WHERE plugin = $plugin AND name = $name;", ("$plugin", plugin), ("$name", name));

    private static string Text(DateTimeOffset at) => at.ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset Time(SqliteDataReader reader, int column) =>
        DateTimeOffset.Parse(reader.GetString(column), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private List<T> Read<T>(string sql, Func<SqliteDataReader, T> row)
    {
        lock (_gate)
        {
            using var connection = Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = sql;
            var found = new List<T>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                found.Add(row(reader));
            return found;
        }
    }

    private void Write(string sql, params (string Name, object Value)[] values)
    {
        lock (_gate)
        {
            using var connection = Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (name, value) in values)
                cmd.Parameters.AddWithValue(name, value);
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
