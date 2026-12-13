using System.Buffers.Binary;

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Conversation;

/// <summary>
/// The index of an agent's indexed mount in SQLite, in the file the conversation and memory stores share: a row a file
/// (<c>file_index</c>), its vectors per kind and embedding model (<c>file_index_vectors</c>), the mount's cursor
/// (<c>file_index_state</c>) and a full-text index over each file's name and text (<c>file_index_search</c>), all under the
/// agent (the <c>plugin</c> column) and the person.
/// <para>
/// Writes are serialised through a process lock and WAL lets reads run concurrently, as the memory store does. The index is
/// FTS5 with the <c>unicode61</c> tokenizer folding accents, and each word of a query matches as a prefix.
/// </para>
/// </summary>
public sealed class SqliteFileIndexStore : IFileIndexStore
{
    private readonly string _connectionString;
    private readonly object _writeGate = new();

    public SqliteFileIndexStore(IOptions<ConversationOptions> conversation)
    {
        var path = string.IsNullOrWhiteSpace(conversation.Value.DatabasePath)
            ? Path.Combine(AppContext.BaseDirectory, "conversations.db")
            : conversation.Value.DatabasePath;
        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, DefaultTimeout = 5 }.ToString();

        using var connection = Open();
        StoreSchema.Ensure(connection, path);
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS file_index (
                person      TEXT NOT NULL,
                plugin      TEXT NOT NULL,
                path        TEXT NOT NULL,
                version     TEXT NOT NULL,
                kind        TEXT NOT NULL,
                mime        TEXT,
                day         TEXT,
                place       TEXT,
                size        INTEGER,
                text        TEXT,
                text_by     TEXT,
                text_model  TEXT,
                embed_hash  TEXT,
                failed      TEXT,
                text_at     TEXT,
                PRIMARY KEY (person, plugin, path)
            );
            -- A row's vector per kind (picture, text) and embedding model, of what text_hash names; little-endian float32s.
            CREATE TABLE IF NOT EXISTS file_index_vectors (
                person      TEXT NOT NULL,
                plugin      TEXT NOT NULL,
                path        TEXT NOT NULL,
                vkind       TEXT NOT NULL,
                model       TEXT NOT NULL,
                text_hash   TEXT NOT NULL,
                vector      BLOB NOT NULL,
                PRIMARY KEY (person, plugin, path, vkind, model)
            );
            CREATE TABLE IF NOT EXISTS file_index_state (
                person      TEXT NOT NULL,
                plugin      TEXT NOT NULL,
                cursor      TEXT,
                PRIMARY KEY (person, plugin)
            );
            CREATE VIRTUAL TABLE IF NOT EXISTS file_index_search USING fts5(
                name, text,
                person UNINDEXED, plugin UNINDEXED, path UNINDEXED,
                tokenize = 'unicode61 remove_diacritics 2'
            );
            """;
        cmd.ExecuteNonQuery();
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }

    // The store's work is synchronous, so a call completes before it returns; a failure rides the returned task.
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

    public Task<string?> CursorAsync(string person, string agent, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () =>
        {
            using var connection = Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT cursor FROM file_index_state WHERE person = $person AND plugin = $agent;";
            Bind(cmd, person, agent);
            return cmd.ExecuteScalar() as string;
        });

    public Task<(int Changed, int Removed)> ApplyAsync(
        string person, string agent, IReadOnlyList<FileIndexEntry> changed, IReadOnlyList<string> removed, string? cursor,
        CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () =>
        {
            lock (_writeGate)
            {
                using var connection = Open();
                Execute(connection, "BEGIN IMMEDIATE;");
                try
                {
                    var changes = 0;
                    foreach (var entry in changed)
                    {
                        changes += Upsert(connection, person, agent, entry) ? 1 : 0;
                        Reindex(connection, person, agent, entry.Path);
                    }
                    var gone = 0;
                    foreach (var path in removed.Distinct(StringComparer.Ordinal))
                        gone += Delete(connection, person, agent, path) ? 1 : 0;
                    if (cursor is not null)
                    {
                        using var state = connection.CreateCommand();
                        state.CommandText =
                            """
                            INSERT INTO file_index_state (person, plugin, cursor) VALUES ($person, $agent, $cursor)
                            ON CONFLICT (person, plugin) DO UPDATE SET cursor = $cursor;
                            """;
                        Bind(state, person, agent);
                        state.Parameters.AddWithValue("$cursor", cursor);
                        state.ExecuteNonQuery();
                    }

                    Execute(connection, "COMMIT;");
                    return (changes, gone);
                }
                catch
                {
                    Execute(connection, "ROLLBACK;");
                    throw;
                }
            }
        });

    // True when the row is new or its version differs, so the file is read again.
    private static bool Upsert(SqliteConnection connection, string person, string agent, FileIndexEntry entry)
    {
        using var find = connection.CreateCommand();
        find.CommandText = "SELECT version, text_by FROM file_index WHERE person = $person AND plugin = $agent AND path = $path;";
        Bind(find, person, agent);
        find.Parameters.AddWithValue("$path", entry.Path);
        string? version = null, by = null;
        using (var reader = find.ExecuteReader())
        {
            if (reader.Read())
            {
                version = reader.GetString(0);
                by = reader.IsDBNull(1) ? null : reader.GetString(1);
            }
        }

        if (version is null)
        {
            using var insert = connection.CreateCommand();
            insert.CommandText =
                """
                INSERT INTO file_index (person, plugin, path, version, kind, mime, day, place, size)
                VALUES ($person, $agent, $path, $version, $kind, $mime, $day, $place, $size);
                """;
            BindMetadata(insert, person, agent, entry);
            insert.ExecuteNonQuery();
            return true;
        }

        var same = version == entry.Version;
        using var update = connection.CreateCommand();
        // A file that changed is read again: its text goes unless the person wrote it, and its vectors are of the old file.
        update.CommandText = same
            ? "UPDATE file_index SET kind = $kind, mime = $mime, day = $day, place = $place, size = $size WHERE person = $person AND plugin = $agent AND path = $path;"
            : by == "person"
                ? "UPDATE file_index SET version = $version, kind = $kind, mime = $mime, day = $day, place = $place, size = $size, failed = NULL WHERE person = $person AND plugin = $agent AND path = $path;"
                : "UPDATE file_index SET version = $version, kind = $kind, mime = $mime, day = $day, place = $place, size = $size, text = NULL, text_by = NULL, text_model = NULL, embed_hash = NULL, failed = NULL, text_at = NULL WHERE person = $person AND plugin = $agent AND path = $path;";
        BindMetadata(update, person, agent, entry);
        update.ExecuteNonQuery();
        if (same)
            return false;

        DeleteVectors(connection, person, agent, entry.Path);
        return true;
    }

    private static void BindMetadata(SqliteCommand cmd, string person, string agent, FileIndexEntry entry)
    {
        Bind(cmd, person, agent);
        cmd.Parameters.AddWithValue("$path", entry.Path);
        cmd.Parameters.AddWithValue("$version", entry.Version);
        cmd.Parameters.AddWithValue("$kind", entry.Kind);
        cmd.Parameters.AddWithValue("$mime", (object?)entry.MimeType ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$day", (object?)entry.Day ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$place", (object?)entry.Place ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$size", (object?)entry.Size ?? DBNull.Value);
    }

    private static bool Delete(SqliteConnection connection, string person, string agent, string path)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM file_index WHERE person = $person AND plugin = $agent AND path = $path;";
        Bind(cmd, person, agent);
        cmd.Parameters.AddWithValue("$path", path);
        var deleted = cmd.ExecuteNonQuery() > 0;
        DeleteVectors(connection, person, agent, path);
        Unindex(connection, person, agent, path);
        return deleted;
    }

    private static void DeleteVectors(SqliteConnection connection, string person, string agent, string path)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM file_index_vectors WHERE person = $person AND plugin = $agent AND path = $path;";
        Bind(cmd, person, agent);
        cmd.Parameters.AddWithValue("$path", path);
        cmd.ExecuteNonQuery();
    }

    private static void Unindex(SqliteConnection connection, string person, string agent, string path)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM file_index_search WHERE person = $person AND plugin = $agent AND path = $path;";
        Bind(cmd, person, agent);
        cmd.Parameters.AddWithValue("$path", path);
        cmd.ExecuteNonQuery();
    }

    // A row's words: its folders and name, its day (as written and as its month and year) and its place, so a file is found
    // by where it is, when and where it was taken before anything reads it; and its text when it has one.
    private static void Reindex(SqliteConnection connection, string person, string agent, string path)
    {
        Unindex(connection, person, agent, path);
        using var find = connection.CreateCommand();
        find.CommandText = "SELECT day, place, text FROM file_index WHERE person = $person AND plugin = $agent AND path = $path;";
        Bind(find, person, agent);
        find.Parameters.AddWithValue("$path", path);
        string? day, place, text;
        using (var reader = find.ExecuteReader())
        {
            if (!reader.Read())
                return;
            day = reader.IsDBNull(0) ? null : reader.GetString(0);
            place = reader.IsDBNull(1) ? null : reader.GetString(1);
            text = reader.IsDBNull(2) ? null : reader.GetString(2);
        }

        using var cmd = connection.CreateCommand();
        cmd.CommandText = "INSERT INTO file_index_search (name, text, person, plugin, path) VALUES ($name, $text, $person, $agent, $path);";
        Bind(cmd, person, agent);
        cmd.Parameters.AddWithValue("$path", path);
        cmd.Parameters.AddWithValue("$name", Names(path, day, place));
        cmd.Parameters.AddWithValue("$text", text ?? "");
        cmd.ExecuteNonQuery();
    }

    /// <summary>The words a row is found by before its text: its folders and name split into words, its day and place.</summary>
    internal static string Names(string path, string? day, string? place)
    {
        var words = new List<string> { string.Join(' ', path.Split(['/', '_', '-', '.', ' '], StringSplitOptions.RemoveEmptyEntries)) };
        if (day is not null)
        {
            words.Add(day);
            if (DateOnly.TryParseExact(day, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var date))
                words.Add(date.ToString("MMMM yyyy", System.Globalization.CultureInfo.InvariantCulture));
        }

        if (!string.IsNullOrWhiteSpace(place))
            words.Add(place);
        return string.Join(' ', words);
    }

    private const string Columns = "path, version, kind, mime, day, place, size, text, text_by, text_model, embed_hash, failed, text_at";

    private static FileIndexEntry Read(SqliteDataReader reader, bool withText) => new(
        reader.GetString(0), reader.GetString(1), reader.GetString(2),
        reader.IsDBNull(3) ? null : reader.GetString(3),
        reader.IsDBNull(4) ? null : reader.GetString(4),
        reader.IsDBNull(5) ? null : reader.GetString(5),
        reader.IsDBNull(6) ? null : reader.GetInt64(6),
        withText && !reader.IsDBNull(7) ? reader.GetString(7) : null,
        reader.IsDBNull(8) ? null : reader.GetString(8),
        reader.IsDBNull(9) ? null : reader.GetString(9),
        reader.IsDBNull(10) ? null : reader.GetString(10),
        reader.IsDBNull(11) ? null : reader.GetString(11),
        reader.IsDBNull(12) ? null : DateTimeOffset.Parse(reader.GetString(12), System.Globalization.CultureInfo.InvariantCulture));

    public Task<IReadOnlyList<FileIndexEntry>> ListAsync(
        string person, string agent, IReadOnlyCollection<string>? textOf = null, CancellationToken cancellationToken = default) =>
        Complete<IReadOnlyList<FileIndexEntry>>(cancellationToken, () =>
        {
            using var connection = Open();
            using var cmd = connection.CreateCommand();
            var kinds = (textOf ?? []).Select((kind, i) => (Name: $"$k{i}", Kind: kind)).ToList();
            var text = kinds.Count == 0 ? "NULL" : $"CASE WHEN kind IN ({string.Join(", ", kinds.Select(k => k.Name))}) THEN text END";
            cmd.CommandText =
                $"SELECT path, version, kind, mime, day, place, size, {text}, text_by, text_model, embed_hash, failed, text_at FROM file_index"
                + " WHERE person = $person AND plugin = $agent ORDER BY day IS NULL, day DESC, path DESC;";
            Bind(cmd, person, agent);
            foreach (var (name, kind) in kinds)
                cmd.Parameters.AddWithValue(name, kind);
            var rows = new List<FileIndexEntry>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                rows.Add(Read(reader, withText: true));
            return rows;
        });

    public Task<FileIndexEntry?> GetAsync(string person, string agent, string path, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () =>
        {
            using var connection = Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = $"SELECT {Columns} FROM file_index WHERE person = $person AND plugin = $agent AND path = $path;";
            Bind(cmd, person, agent);
            cmd.Parameters.AddWithValue("$path", path);
            using var reader = cmd.ExecuteReader();
            return reader.Read() ? Read(reader, withText: true) : null;
        });

    public Task<int> CountAsync(string person, string agent, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () =>
        {
            using var connection = Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM file_index WHERE person = $person AND plugin = $agent;";
            Bind(cmd, person, agent);
            return Convert.ToInt32(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
        });

    public Task<bool> SetTextAsync(
        string person, string agent, string path, string? text, string? by, string? model, string? embedHash,
        DateTimeOffset? at = null, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () =>
        {
            lock (_writeGate)
            {
                using var connection = Open();
                Execute(connection, "BEGIN IMMEDIATE;");
                try
                {
                    using var cmd = connection.CreateCommand();
                    cmd.CommandText =
                        """
                        UPDATE file_index SET text = $text, text_by = $by, text_model = $model, embed_hash = $hash, text_at = $at
                        WHERE person = $person AND plugin = $agent AND path = $path;
                        """;
                    Bind(cmd, person, agent);
                    cmd.Parameters.AddWithValue("$path", path);
                    cmd.Parameters.AddWithValue("$text", (object?)text ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$by", (object?)by ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$model", (object?)model ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$hash", (object?)embedHash ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$at", at is { } when ? when.ToString("O", System.Globalization.CultureInfo.InvariantCulture) : DBNull.Value);
                    var found = cmd.ExecuteNonQuery() > 0;
                    if (found)
                        Reindex(connection, person, agent, path);

                    Execute(connection, "COMMIT;");
                    return found;
                }
                catch
                {
                    Execute(connection, "ROLLBACK;");
                    throw;
                }
            }
        });

    public Task<int> ResetTextAsync(string person, string agent, string? path, bool includingPerson, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () =>
        {
            lock (_writeGate)
            {
                using var connection = Open();
                Execute(connection, "BEGIN IMMEDIATE;");
                try
                {
                    var paths = new List<string>();
                    using (var select = connection.CreateCommand())
                    {
                        select.CommandText =
                            "SELECT path FROM file_index WHERE person = $person AND plugin = $agent AND ($path IS NULL OR path = $path)"
                            + " AND (text_by IS NOT NULL) AND ($person_too = 1 OR text_by <> 'person');";
                        Bind(select, person, agent);
                        select.Parameters.AddWithValue("$path", (object?)path ?? DBNull.Value);
                        select.Parameters.AddWithValue("$person_too", includingPerson ? 1 : 0);
                        using var reader = select.ExecuteReader();
                        while (reader.Read())
                            paths.Add(reader.GetString(0));
                    }

                    foreach (var each in paths)
                    {
                        using var clear = connection.CreateCommand();
                        clear.CommandText =
                            "UPDATE file_index SET text = NULL, text_by = NULL, text_model = NULL, embed_hash = NULL, failed = NULL, text_at = NULL WHERE person = $person AND plugin = $agent AND path = $path;";
                        Bind(clear, person, agent);
                        clear.Parameters.AddWithValue("$path", each);
                        clear.ExecuteNonQuery();
                        Reindex(connection, person, agent, each);
                    }

                    Execute(connection, "COMMIT;");
                    return paths.Count;
                }
                catch
                {
                    Execute(connection, "ROLLBACK;");
                    throw;
                }
            }
        });

    public Task<bool> MarkFailedAsync(string person, string agent, string path, string version, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () =>
        {
            lock (_writeGate)
            {
                using var connection = Open();
                using var cmd = connection.CreateCommand();
                cmd.CommandText = "UPDATE file_index SET failed = $version WHERE person = $person AND plugin = $agent AND path = $path;";
                Bind(cmd, person, agent);
                cmd.Parameters.AddWithValue("$path", path);
                cmd.Parameters.AddWithValue("$version", version);
                return cmd.ExecuteNonQuery() > 0;
            }
        });

    public Task<bool> SetVectorAsync(
        string person, string agent, string path, string vectorKind, FileVector vector, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () =>
        {
            if (string.IsNullOrEmpty(vector.Model))
                return false;
            lock (_writeGate)
            {
                using var connection = Open();
                using (var exists = connection.CreateCommand())
                {
                    exists.CommandText = "SELECT 1 FROM file_index WHERE person = $person AND plugin = $agent AND path = $path;";
                    Bind(exists, person, agent);
                    exists.Parameters.AddWithValue("$path", path);
                    if (exists.ExecuteScalar() is null)
                        return false;
                }

                var bytes = new byte[vector.Vector.Length * sizeof(float)];
                for (var i = 0; i < vector.Vector.Length; i++)
                    BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * sizeof(float)), vector.Vector[i]);
                using var cmd = connection.CreateCommand();
                cmd.CommandText =
                    """
                    INSERT INTO file_index_vectors (person, plugin, path, vkind, model, text_hash, vector)
                    VALUES ($person, $agent, $path, $vkind, $model, $hash, $vector)
                    ON CONFLICT (person, plugin, path, vkind, model) DO UPDATE SET text_hash = $hash, vector = $vector;
                    """;
                Bind(cmd, person, agent);
                cmd.Parameters.AddWithValue("$path", path);
                cmd.Parameters.AddWithValue("$vkind", vectorKind);
                cmd.Parameters.AddWithValue("$model", vector.Model);
                cmd.Parameters.AddWithValue("$hash", vector.TextHash);
                cmd.Parameters.AddWithValue("$vector", bytes);
                cmd.ExecuteNonQuery();
                return true;
            }
        });

    public Task<IReadOnlyList<FileVector>> VectorsAsync(
        string person, string agent, string vectorKind, string model, CancellationToken cancellationToken = default) =>
        Complete<IReadOnlyList<FileVector>>(cancellationToken, () =>
        {
            if (string.IsNullOrEmpty(model))
                return [];
            using var connection = Open();
            using var cmd = connection.CreateCommand();
            // A text vector stands for its row only while the row's text is what it was made from.
            cmd.CommandText =
                """
                SELECT v.path, v.text_hash, v.vector
                FROM file_index_vectors v JOIN file_index r ON r.person = v.person AND r.plugin = v.plugin AND r.path = v.path
                WHERE v.person = $person AND v.plugin = $agent AND v.vkind = $vkind AND v.model = $model
                  AND (v.vkind <> 'text' OR r.embed_hash = v.text_hash);
                """;
            Bind(cmd, person, agent);
            cmd.Parameters.AddWithValue("$vkind", vectorKind);
            cmd.Parameters.AddWithValue("$model", model);
            var vectors = new List<FileVector>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var bytes = (byte[])reader.GetValue(2);
                var floats = new float[bytes.Length / sizeof(float)];
                for (var i = 0; i < floats.Length; i++)
                    floats[i] = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(i * sizeof(float)));
                vectors.Add(new FileVector(reader.GetString(0), model, reader.GetString(1), floats));
            }

            return vectors;
        });

    public Task<IReadOnlyDictionary<string, string>> VectorHashesAsync(
        string person, string agent, string vectorKind, string model, CancellationToken cancellationToken = default) =>
        Complete<IReadOnlyDictionary<string, string>>(cancellationToken, () =>
        {
            using var connection = Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText =
                "SELECT path, text_hash FROM file_index_vectors WHERE person = $person AND plugin = $agent AND vkind = $vkind AND model = $model;";
            Bind(cmd, person, agent);
            cmd.Parameters.AddWithValue("$vkind", vectorKind);
            cmd.Parameters.AddWithValue("$model", model);
            var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                hashes[reader.GetString(0)] = reader.GetString(1);
            return hashes;
        });

    public Task<IReadOnlyList<string>> SearchAsync(
        string person, string agent, IReadOnlyList<string> words, int limit, CancellationToken cancellationToken = default) =>
        Complete<IReadOnlyList<string>>(cancellationToken, () =>
        {
            if (limit <= 0 || MatchExpression(string.Join(' ', words)) is not { } match)
                return [];
            using var connection = Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText =
                """
                SELECT path FROM file_index_search
                WHERE file_index_search MATCH $match AND person = $person AND plugin = $agent
                ORDER BY bm25(file_index_search)
                LIMIT $limit;
                """;
            Bind(cmd, person, agent);
            cmd.Parameters.AddWithValue("$match", match);
            cmd.Parameters.AddWithValue("$limit", limit);
            var paths = new List<string>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                paths.Add(reader.GetString(0));
            return paths;
        });

    public Task<int> DeleteAllAsync(string person, string agent, CancellationToken cancellationToken = default) =>
        Complete(cancellationToken, () =>
        {
            lock (_writeGate)
            {
                using var connection = Open();
                Execute(connection, "BEGIN IMMEDIATE;");
                try
                {
                    var deleted = 0;
                    foreach (var table in new[] { "file_index_vectors", "file_index_search", "file_index_state", "file_index" })
                    {
                        using var cmd = connection.CreateCommand();
                        cmd.CommandText = $"DELETE FROM {table} WHERE person = $person AND plugin = $agent;";
                        Bind(cmd, person, agent);
                        var count = cmd.ExecuteNonQuery();
                        if (table == "file_index")
                            deleted = count;
                    }

                    Execute(connection, "COMMIT;");
                    return deleted;
                }
                catch
                {
                    Execute(connection, "ROLLBACK;");
                    throw;
                }
            }
        });

    private static void Bind(SqliteCommand cmd, string person, string agent)
    {
        cmd.Parameters.AddWithValue("$person", person);
        cmd.Parameters.AddWithValue("$agent", agent);
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// The FTS5 expression for a query: each word of it, as letters and digits, quoted and matched as a prefix, any one
    /// of them enough, so the ranking rather than an exact phrase decides. A word of one character is left out while a
    /// longer one stands, since as a prefix it matches nearly everything (the <c>s</c> of "Lucia's"). Null when the
    /// query holds no word.
    /// </summary>
    internal static string? MatchExpression(string? query)
    {
        var words = new List<string>();
        var word = new System.Text.StringBuilder();
        foreach (var c in (query ?? string.Empty) + " ")
        {
            if (char.IsLetterOrDigit(c))
            {
                word.Append(c);
                continue;
            }

            if (word.Length > 0)
            {
                words.Add(word.ToString());
                word.Clear();
            }
        }

        if (words.Any(w => w.Length > 1))
            words.RemoveAll(w => w.Length == 1);
        return words.Count == 0 ? null : string.Join(" OR ", words.Distinct(StringComparer.OrdinalIgnoreCase).Select(w => $"\"{w}\"*"));
    }
}
