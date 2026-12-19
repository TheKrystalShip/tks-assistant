using System.Globalization;

using Microsoft.Data.Sqlite;

namespace TheKrystalShip.Assistant.Front.Identity;

/// <summary>
/// The standing grants, in a SQLite file of their own that only the front's account reads, or in memory alone
/// (<see cref="InMemory"/>). A grant is a refresh token: whoever holds it can act as the person at every product they use
/// the assistant with, so the file is created readable by its owner alone and nothing here logs a token.
/// </summary>
internal sealed class GrantStore
{
    private readonly string? _connectionString;
    private readonly Lock _gate = new();

    /// <summary>A store that keeps nothing: the grants live in memory alone, and a restart asks every person's next visit for theirs.</summary>
    public static GrantStore InMemory() => new();

    private GrantStore()
    {
    }

    public GrantStore(string path)
    {
        var full = Path.GetFullPath(path);
        if (Path.GetDirectoryName(full) is { Length: > 0 } directory)
            Directory.CreateDirectory(directory);

        // The file exists, owner-only, before SQLite opens it, so there is no moment it is wider.
        if (!File.Exists(full))
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using var created = new FileStream(full, options);
        }

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = full,
            Mode = SqliteOpenMode.ReadWriteCreate,
            DefaultTimeout = 5,
        }.ToString();

        using var connection = Open();
        using var create = connection.CreateCommand();
        create.CommandText =
            """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS assistant_grants (
                subject        TEXT PRIMARY KEY,
                refresh_token  TEXT NOT NULL,
                started_at     TEXT NOT NULL,
                used_at        TEXT NOT NULL,
                ended_at       TEXT,
                ended_because  TEXT
            );
            """;
        create.ExecuteNonQuery();
    }

    /// <summary>Every grant held, ended ones included, as they were last written.</summary>
    public IReadOnlyList<GrantRecord> All()
    {
        if (_connectionString is null)
            return [];

        lock (_gate)
        {
            using var connection = Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT subject, refresh_token, started_at, used_at, ended_at, ended_because FROM assistant_grants";
            using var reader = cmd.ExecuteReader();
            var found = new List<GrantRecord>();
            while (reader.Read())
                found.Add(new GrantRecord
                {
                    Subject = reader.GetString(0),
                    RefreshToken = reader.GetString(1),
                    StartedAt = Parse(reader.GetString(2)),
                    UsedAt = Parse(reader.GetString(3)),
                    EndedAt = reader.IsDBNull(4) ? null : Parse(reader.GetString(4)),
                    EndedBecause = reader.IsDBNull(5) ? null : reader.GetString(5),
                });
            return found;
        }
    }

    /// <summary>Keeps the grant as given, replacing the person's earlier one.</summary>
    public void Write(GrantRecord grant)
    {
        if (_connectionString is null)
            return;

        lock (_gate)
        {
            using var connection = Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText =
                """
                INSERT INTO assistant_grants (subject, refresh_token, started_at, used_at, ended_at, ended_because)
                VALUES ($subject, $token, $started, $used, $ended, $because)
                ON CONFLICT(subject) DO UPDATE SET
                    refresh_token = excluded.refresh_token, started_at = excluded.started_at, used_at = excluded.used_at,
                    ended_at = excluded.ended_at, ended_because = excluded.ended_because
                """;
            cmd.Parameters.AddWithValue("$subject", grant.Subject);
            cmd.Parameters.AddWithValue("$token", grant.RefreshToken);
            cmd.Parameters.AddWithValue("$started", Text(grant.StartedAt));
            cmd.Parameters.AddWithValue("$used", Text(grant.UsedAt));
            cmd.Parameters.AddWithValue("$ended", grant.EndedAt is { } ended ? Text(ended) : DBNull.Value);
            cmd.Parameters.AddWithValue("$because", grant.EndedBecause is { } because ? because : DBNull.Value);
            cmd.ExecuteNonQuery();
        }
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }

    private static string Text(DateTimeOffset at) => at.ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset Parse(string text) => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture);
}

/// <summary>A grant as the store keeps it.</summary>
internal sealed record GrantRecord
{
    public string Subject { get; init; } = "";

    public string RefreshToken { get; init; } = "";

    public DateTimeOffset StartedAt { get; init; }

    public DateTimeOffset UsedAt { get; init; }

    public DateTimeOffset? EndedAt { get; init; }

    public string? EndedBecause { get; init; }
}
