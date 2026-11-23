using System.Globalization;
using System.Text.Json;

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Conversation;

/// <summary>
/// What the assistant knows about a person in SQLite: an append-only log (<c>person_entries</c>) of fields
/// written and cleared and situations noted and ended, resolved latest-wins per <c>(person, section, key)</c>.
/// It shares the conversation store's database file, as memory does. Writes are serialised through a process
/// lock; SQLite performs its work on the calling thread, so the async methods complete before they return.
/// </summary>
public sealed class SqlitePersonStore : IPersonStore
{
    private const string Facts = "fact";
    private const string Situations = "situation";

    private const string KindWrite = "write";
    private const string KindCleared = "cleared";

    private readonly string _connectionString;
    private readonly string _databasePath;
    private readonly PersonOptions _options;
    private readonly Lock _writeGate = new();

    public SqlitePersonStore(IOptions<ConversationOptions> conversation, IOptions<PersonOptions> options)
    {
        _options = options.Value;
        _databasePath = string.IsNullOrWhiteSpace(conversation.Value.DatabasePath)
            ? Path.Combine(AppContext.BaseDirectory, "conversations.db")
            : conversation.Value.DatabasePath;

        var directory = Path.GetDirectoryName(Path.GetFullPath(_databasePath));
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            DefaultTimeout = 5,
        }.ToString();

        using var connection = Open();
        StoreSchema.Ensure(connection, _databasePath);
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS person_entries (
                id          INTEGER PRIMARY KEY AUTOINCREMENT,
                person      TEXT    NOT NULL,
                plugin      TEXT    NOT NULL,
                section     TEXT    NOT NULL,
                entry_key   TEXT    NOT NULL,
                kind        TEXT    NOT NULL,
                created_at  TEXT    NOT NULL,
                payload     TEXT    NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_person_entries
                ON person_entries (person, section, entry_key, id);
            """;
        cmd.ExecuteNonQuery();
    }

    public Task<IReadOnlyList<PersonFactRecord>> ListFactsAsync(string person, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => (IReadOnlyList<PersonFactRecord>)
            [.. Standing(person, Facts).Select(row => ReadFact(row)).OfType<PersonFactRecord>()]);

    public Task WriteFactAsync(string person, PersonFactRecord fact, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () =>
        {
            Require(person, fact.Key, fact.Plugin);
            lock (_writeGate)
                Insert(person, fact.Plugin, Facts, fact.Key, KindWrite, fact.WrittenAt,
                    JsonSerializer.Serialize(new PersonFactPayload(fact.Value, fact.Entries, fact.Origin), StoreJsonContext.Default.PersonFactPayload));
            return true;
        });

    public Task<bool> ClearFactAsync(string person, string key, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => Clear(person, Facts, key) is not null);

    public Task<IReadOnlyList<SituationRecord>> ListSituationsAsync(string person, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => (IReadOnlyList<SituationRecord>)
            [.. Standing(person, Situations).Select(row => ReadSituation(row)).OfType<SituationRecord>()
                .OrderByDescending(s => s.Since).ThenBy(s => s.Key, StringComparer.Ordinal)]);

    public Task<bool> WriteSituationAsync(string person, SituationRecord situation, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () =>
        {
            Require(person, situation.Key, situation.Plugin);
            lock (_writeGate)
            {
                // A rewrite adds nothing to the count, so it goes through at the cap; checked under the gate so
                // two turns cannot both take the last place.
                var standing = Standing(person, Situations);
                if (standing.All(row => row.Key != situation.Key) && standing.Count >= _options.MaxSituations)
                    return false;

                Insert(person, situation.Plugin, Situations, situation.Key, KindWrite, situation.Since,
                    JsonSerializer.Serialize(
                        new SituationPayload(situation.Text, Day(situation.Ends), Day(situation.CheckBack), situation.Origin),
                        StoreJsonContext.Default.SituationPayload));
                return true;
            }
        });

    public Task<SituationRecord?> EndSituationAsync(string person, string key, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () => Clear(person, Situations, key) is { } ended ? ReadSituation(ended) : null);

    private static void Require(string person, string key, string plugin)
    {
        if (string.IsNullOrEmpty(person) || string.IsNullOrEmpty(key))
            throw new ArgumentException("An entry names its person and its key.");
        if (string.IsNullOrWhiteSpace(plugin))
            throw new ArgumentException("An entry records the plugin that made it.");
    }

    // Appends a clearing entry over what stands, and answers what stood; null when nothing did.
    private Row? Clear(string person, string section, string key)
    {
        if (string.IsNullOrEmpty(person) || string.IsNullOrEmpty(key))
            return null;

        lock (_writeGate)
        {
            if (Standing(person, section).FirstOrDefault(row => row.Key == key) is not { } stood)
                return null;

            Insert(person, string.Empty, section, key, KindCleared, DateTimeOffset.UtcNow, string.Empty);
            return stood;
        }
    }

    private sealed record Row(string Key, string CreatedAt, string Payload, string Plugin);

    // The newest entry of each key in a section, when it is a write.
    private List<Row> Standing(string person, string section)
    {
        if (string.IsNullOrEmpty(person))
            return [];

        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            SELECT entry_key, created_at, payload, plugin FROM (
                SELECT entry_key, kind, created_at, payload, plugin,
                       ROW_NUMBER() OVER (PARTITION BY entry_key ORDER BY id DESC) AS rn
                FROM person_entries
                WHERE person = $person AND section = $section
            ) WHERE rn = 1 AND kind = $write;
            """;
        cmd.Parameters.AddWithValue("$person", person);
        cmd.Parameters.AddWithValue("$section", section);
        cmd.Parameters.AddWithValue("$write", KindWrite);

        var rows = new List<Row>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            rows.Add(new Row(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
        return rows;
    }

    // A payload that will not read answers null, so one bad row does not take out the rest.
    private static PersonFactRecord? ReadFact(Row row)
    {
        try
        {
            return JsonSerializer.Deserialize(row.Payload, StoreJsonContext.Default.PersonFactPayload) is { } stored
                ? new PersonFactRecord(row.Key, stored.Value, stored.Entries, When(row.CreatedAt), stored.Origin, row.Plugin)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static SituationRecord? ReadSituation(Row row)
    {
        try
        {
            return JsonSerializer.Deserialize(row.Payload, StoreJsonContext.Default.SituationPayload) is { } stored
                ? new SituationRecord(
                    row.Key, stored.Text, When(row.CreatedAt), DayOf(stored.Ends), DayOf(stored.CheckBack), stored.Origin, row.Plugin)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static DateTimeOffset When(string text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) ? at : DateTimeOffset.MinValue;

    private static string? Day(DateOnly? day) => day?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static DateOnly? DayOf(string? text) =>
        DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null;

    private void Insert(string person, string plugin, string section, string key, string kind, DateTimeOffset at, string payload)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            INSERT INTO person_entries (person, plugin, section, entry_key, kind, created_at, payload)
            VALUES ($person, $plugin, $section, $key, $kind, $at, $payload);
            """;
        cmd.Parameters.AddWithValue("$person", person);
        cmd.Parameters.AddWithValue("$plugin", plugin);
        cmd.Parameters.AddWithValue("$section", section);
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$kind", kind);
        cmd.Parameters.AddWithValue("$at", at.ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$payload", payload);
        cmd.ExecuteNonQuery();
    }

    private static Task<T> Complete<T>(CancellationToken cancellationToken, Func<T> work)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<T>(cancellationToken);
        try
        {
            return Task.FromResult(work());
        }
        catch (Exception ex)
        {
            return Task.FromException<T>(ex);
        }
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }
}
