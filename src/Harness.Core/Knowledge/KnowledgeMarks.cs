using Microsoft.Data.Sqlite;

namespace TheKrystalShip.Harness.Knowledge;

/// <summary>What a mark says happened to a source or a path of it.</summary>
public static class KnowledgeMarkKinds
{
    /// <summary>An operator added the directory (path empty).</summary>
    public const string Added = "added";

    /// <summary>An operator took the file or folder out of the source.</summary>
    public const string Removed = "removed";

    /// <summary>The harness moved an earlier version's confirmed sections into documents.</summary>
    public const string Moved = "moved";

    /// <summary>An operator wrote the Markdown document last.</summary>
    public const string Edited = "edited";
}

/// <summary>One mark: who did it, and when.</summary>
public sealed record KnowledgeMark(string By, DateTimeOffset At);

/// <summary>
/// Who added a directory, took a file out, or wrote a document, and when: what the engine's index does not keep. Rows
/// live in the harness's database, by agent, source and path. Nothing here decides what is searched.
/// </summary>
public sealed class KnowledgeMarks
{
    private readonly string _connectionString;
    private readonly Lock _write = new();

    /// <summary>Opens the table in the harness's database.</summary>
    public KnowledgeMarks(HarnessState state)
    {
        Directory.CreateDirectory(state.Directory);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = state.DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            DefaultTimeout = 5,
        }.ToString();
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            CREATE TABLE IF NOT EXISTS harness_knowledge_marks (
                agent  TEXT NOT NULL,
                source TEXT NOT NULL,
                path   TEXT NOT NULL,
                kind   TEXT NOT NULL,
                by     TEXT NOT NULL,
                at     TEXT NOT NULL,
                PRIMARY KEY (agent, source, path, kind)
            );
            """;
        cmd.ExecuteNonQuery();
    }

    /// <summary>Sets the mark, replacing the one the path had of that kind.</summary>
    public void Set(string agent, string source, string path, string kind, string by, DateTimeOffset at)
    {
        lock (_write)
        {
            using var connection = Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText =
                "INSERT INTO harness_knowledge_marks (agent, source, path, kind, by, at) VALUES ($a, $s, $p, $k, $b, $t) "
                + "ON CONFLICT (agent, source, path, kind) DO UPDATE SET by = $b, at = $t";
            Bind(cmd, agent, source, path, kind);
            cmd.Parameters.AddWithValue("$b", by);
            cmd.Parameters.AddWithValue("$t", at.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Takes the mark away.</summary>
    public void Clear(string agent, string source, string path, string kind)
    {
        lock (_write)
        {
            using var connection = Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "DELETE FROM harness_knowledge_marks WHERE agent = $a AND source = $s AND path = $p AND kind = $k";
            Bind(cmd, agent, source, path, kind);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Takes every mark of a source away.</summary>
    public void ClearSource(string agent, string source)
    {
        lock (_write)
        {
            using var connection = Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "DELETE FROM harness_knowledge_marks WHERE agent = $a AND source = $s";
            cmd.Parameters.AddWithValue("$a", agent);
            cmd.Parameters.AddWithValue("$s", source);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>The marks of a kind in a source, by path.</summary>
    public IReadOnlyDictionary<string, KnowledgeMark> Of(string agent, string source, string kind)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT path, by, at FROM harness_knowledge_marks WHERE agent = $a AND source = $s AND kind = $k";
        cmd.Parameters.AddWithValue("$a", agent);
        cmd.Parameters.AddWithValue("$s", source);
        cmd.Parameters.AddWithValue("$k", kind);
        var marks = new Dictionary<string, KnowledgeMark>(StringComparer.Ordinal);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            marks[reader.GetString(0)] = new KnowledgeMark(
                reader.GetString(1),
                DateTimeOffset.Parse(reader.GetString(2), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind));
        }

        return marks;
    }

    private static void Bind(SqliteCommand cmd, string agent, string source, string path, string kind)
    {
        cmd.Parameters.AddWithValue("$a", agent);
        cmd.Parameters.AddWithValue("$s", source);
        cmd.Parameters.AddWithValue("$p", path);
        cmd.Parameters.AddWithValue("$k", kind);
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }
}
