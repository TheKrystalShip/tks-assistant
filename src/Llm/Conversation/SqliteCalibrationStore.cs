using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Context;

namespace TheKrystalShip.Llm.Conversation;

/// <summary>
/// The learned token ratios in SQLite, one row for each prompt family, in the conversation store's database file. A row
/// holds the model its ratio was learned for; a row for another model is not read, and the next save for the family
/// replaces it.
/// </summary>
public sealed class SqliteCalibrationStore : ICalibrationStore
{
    private readonly string _connectionString;
    private readonly ILogger<SqliteCalibrationStore> _logger;
    private readonly Lock _gate = new();

    public SqliteCalibrationStore(IOptions<ConversationOptions> conversation, ILogger<SqliteCalibrationStore> logger)
    {
        _logger = logger;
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
            CREATE TABLE IF NOT EXISTS token_calibration (
                family        TEXT NOT NULL PRIMARY KEY,
                model         TEXT NOT NULL,
                chars_per_tok REAL NOT NULL
            );
            """;
        create.ExecuteNonQuery();
    }

    public IReadOnlyDictionary<string, double> Load(string model)
    {
        var ratios = new Dictionary<string, double>(StringComparer.Ordinal);
        try
        {
            lock (_gate)
            {
                using var connection = Open();
                using var cmd = connection.CreateCommand();
                cmd.CommandText = "SELECT family, chars_per_tok FROM token_calibration WHERE model = $model;";
                cmd.Parameters.AddWithValue("$model", model);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                    ratios[reader.GetString(0)] = reader.GetDouble(1);
            }
        }
        catch (SqliteException ex)
        {
            _logger.LogWarning(ex, "Could not read the saved token ratios; every family starts at the default");
        }

        return ratios;
    }

    public void Save(string family, string model, double ratio)
    {
        try
        {
            lock (_gate)
            {
                using var connection = Open();
                using var cmd = connection.CreateCommand();
                cmd.CommandText =
                    """
                    INSERT INTO token_calibration (family, model, chars_per_tok) VALUES ($family, $model, $ratio)
                    ON CONFLICT (family) DO UPDATE SET model = excluded.model, chars_per_tok = excluded.chars_per_tok;
                    """;
                cmd.Parameters.AddWithValue("$family", family);
                cmd.Parameters.AddWithValue("$model", model);
                cmd.Parameters.AddWithValue("$ratio", ratio);
                cmd.ExecuteNonQuery();
            }
        }
        catch (SqliteException ex)
        {
            _logger.LogWarning(ex, "Could not save the token ratio of family {Family}", family);
        }
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }
}
