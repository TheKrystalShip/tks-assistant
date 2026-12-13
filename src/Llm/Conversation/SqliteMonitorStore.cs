using System.Text.Json;

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Conversation;

/// <summary>
/// The monitors in SQLite, one row for each, in the conversation store's database file. A row is the monitor as the
/// harness last saved it: unlike a conversation's entries, a monitor's next due time and last result change as it runs, so
/// the row is replaced.
/// </summary>
public sealed class SqliteMonitorStore : IMonitorStore
{
    private readonly string _connectionString;
    private readonly Lock _gate = new();

    public SqliteMonitorStore(IOptions<ConversationOptions> conversation)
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
            CREATE TABLE IF NOT EXISTS monitors (
                plugin   TEXT NOT NULL,
                id       TEXT NOT NULL,
                subject  TEXT NOT NULL,
                payload  TEXT NOT NULL,
                PRIMARY KEY (plugin, id)
            );
            CREATE INDEX IF NOT EXISTS ix_monitors_subject ON monitors (plugin, subject);
            """;
        create.ExecuteNonQuery();
    }

    public Task SaveAsync(MonitorRecord monitor, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            using var connection = Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText =
                """
                INSERT INTO monitors (plugin, id, subject, payload) VALUES ($plugin, $id, $subject, $payload)
                ON CONFLICT (plugin, id) DO UPDATE SET payload = excluded.payload;
                """;
            cmd.Parameters.AddWithValue("$plugin", monitor.Plugin);
            cmd.Parameters.AddWithValue("$id", monitor.Id);
            cmd.Parameters.AddWithValue("$subject", monitor.Subject);
            cmd.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(monitor, StoreJsonContext.Default.MonitorRecord));
            cmd.ExecuteNonQuery();
        }

        return Task.CompletedTask;
    }

    public async Task<MonitorRecord?> GetAsync(string plugin, string id, CancellationToken cancellationToken = default) =>
        (await ListAsync(plugin, null, cancellationToken)).FirstOrDefault(s => s.Id == id);

    public Task<IReadOnlyList<MonitorRecord>> ListAsync(string? plugin, string? subject, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            using var connection = Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText =
                """
                SELECT payload FROM monitors
                WHERE ($plugin IS NULL OR plugin = $plugin) AND ($subject IS NULL OR subject = $subject)
                ORDER BY rowid;
                """;
            cmd.Parameters.AddWithValue("$plugin", (object?)plugin ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$subject", (object?)subject ?? DBNull.Value);
            var found = new List<MonitorRecord>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                if (JsonSerializer.Deserialize(reader.GetString(0), StoreJsonContext.Default.MonitorRecord) is { } record)
                    found.Add(record);
            return Task.FromResult<IReadOnlyList<MonitorRecord>>(found);
        }
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }
}
