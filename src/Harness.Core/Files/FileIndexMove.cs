using System.Globalization;

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

using TheKrystalShip.Embedding;

namespace TheKrystalShip.Harness.Files;

/// <summary>
/// Moves the index of agents' mounts the harness kept in tables of its own (<c>file_index</c>, a row a file under the person
/// and the agent; <c>file_index_vectors</c>, its vectors per model; <c>file_index_state</c>, the cursor; and
/// <c>file_index_search</c>, its words) into the engine's index, once (<c>harness_mount_index</c> records that it ran): every
/// row, with its text and who wrote it (a person's description among them), its failure and its cursor, kept under the
/// person and the agent, and the old tables dropped in the same transaction. A deployment that keeps its vectors
/// (<see cref="HarnessOptions.KeepVectorsOnIndexMove"/>) keeps a picture's vector made of its version and a text vector made
/// of its name and text as they stand, the current model's before another's; every other file waits as the quick pass
/// leaves it.
/// </summary>
internal static class FileIndexMove
{
    private sealed record OldVector(string Kind, string Model, string Hash, float[] Vector);

    /// <param name="model">The model the host embeds with now, whose old vectors are kept first; null for none.</param>
    public static void Run(string databasePath, EmbeddingEngine engine, string? model, bool keepVectors, ILogger logger)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, DefaultTimeout = 5 }.ToString());
        connection.Open();
        if (Moved(connection))
            return;

        var current = ModelFamily.Resolve(model)?.VectorId(model!);
        int files = 0, kept = 0;
        engine.WriteLock.Wait();
        try
        {
            var rows = Exists(connection, "file_index") ? ReadRows(connection) : [];
            var vectors = keepVectors && Exists(connection, "file_index_vectors") ? ReadVectors(connection) : [];
            var cursors = Exists(connection, "file_index_state") ? ReadCursors(connection) : [];

            engine.PrepareConnection(connection);
            using var transaction = connection.BeginTransaction(deferred: false);
            foreach (var (owner, file, embedHash) in rows)
            {
                var held = vectors.GetValueOrDefault((owner, file.File.Path), [])
                    .OrderByDescending(v => ModelFamily.Resolve(v.Model)?.VectorId(v.Model) == current).ToList();
                var picture = held.FirstOrDefault(v => v.Kind == "picture" && v.Hash == file.File.Version);
                var head = embedHash is null ? null : held.FirstOrDefault(v => v.Kind == "text" && v.Hash == embedHash);
                var import = file with
                {
                    PictureVector = picture is null ? null : new MountKeptVector(picture.Model, picture.Vector),
                    TextVector = head is null ? null : new MountKeptVector(head.Model, head.Vector),
                };
                if (EmbeddingEngine.ImportMountFile(connection, transaction, owner, import))
                {
                    files++;
                    kept += (picture is null ? 0 : 1) + (head is null ? 0 : 1);
                }
            }

            foreach (var (owner, cursor) in cursors)
                EmbeddingEngine.ImportMountCursor(connection, transaction, owner, cursor);

            using (var finish = connection.CreateCommand())
            {
                finish.Transaction = transaction;
                finish.CommandText = """
                    DROP TABLE IF EXISTS file_index_search;
                    DROP TABLE IF EXISTS file_index_vectors;
                    DROP TABLE IF EXISTS file_index_state;
                    DROP TABLE IF EXISTS file_index;
                    CREATE TABLE IF NOT EXISTS harness_mount_index (moved_at TEXT NOT NULL);
                    INSERT INTO harness_mount_index (moved_at) VALUES (datetime('now'));
                    """;
                finish.ExecuteNonQuery();
            }

            transaction.Commit();
        }
        finally
        {
            engine.WriteLock.Release();
        }

        EmbeddingEngine.Checkpoint(connection);
        if (files > 0)
            logger.LogInformation("The index of agents' mounts moved into the engine: {Files} files, {Kept} vectors kept", files, kept);
    }

    private static bool Moved(SqliteConnection connection)
    {
        if (!Exists(connection, "harness_mount_index"))
            return false;
        using var probe = connection.CreateCommand();
        probe.CommandText = "SELECT COUNT(*) FROM harness_mount_index;";
        return Convert.ToInt32(probe.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;
    }

    private static bool Exists(SqliteConnection connection, string table)
    {
        using var probe = connection.CreateCommand();
        probe.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name = $name;";
        probe.Parameters.AddWithValue("$name", table);
        return Convert.ToInt32(probe.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;
    }

    // Every row as the engine imports it, with the hash its text vector was made of. The wire's text file is the index's
    // text; a reader's description keeps its first line apart as what the picture is, as the reader wrote it first.
    private static List<(ItemOwner Owner, MountImport File, string? EmbedHash)> ReadRows(SqliteConnection connection)
    {
        var rows = new List<(ItemOwner, MountImport, string?)>();
        using var read = connection.CreateCommand();
        read.CommandText = """
            SELECT person, plugin, path, version, kind, mime, day, place, size, text, text_by, text_model, embed_hash, failed, text_at
            FROM file_index;
            """;
        using var reader = read.ExecuteReader();
        while (reader.Read())
        {
            string? Text(int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
            var text = Text(9);
            var by = Text(10);
            var change = new MountChange(
                reader.GetString(2), reader.GetString(3), MountSource.ToIndex(reader.GetString(4)), Text(5), Text(6), Text(7),
                reader.IsDBNull(8) ? null : reader.GetInt64(8));
            rows.Add((new ItemOwner(reader.GetString(0), reader.GetString(1)), new MountImport(change)
            {
                Text = text,
                TextBy = by,
                TextModel = Text(11),
                TextAt = Text(14) is { } at && DateTimeOffset.TryParse(at, CultureInfo.InvariantCulture, DateTimeStyles.None, out var when) ? when : null,
                What = by == TextAuthors.Reader && text is { Length: > 0 } ? text.Split('\n')[0].Trim() : null,
                Failed = Text(13),
            }, Text(12)));
        }

        return rows;
    }

    private static Dictionary<(ItemOwner, string), List<OldVector>> ReadVectors(SqliteConnection connection)
    {
        var vectors = new Dictionary<(ItemOwner, string), List<OldVector>>();
        using var read = connection.CreateCommand();
        read.CommandText = "SELECT person, plugin, path, vkind, model, text_hash, vector FROM file_index_vectors;";
        using var reader = read.ExecuteReader();
        while (reader.Read())
        {
            var bytes = (byte[])reader.GetValue(6);
            var vector = new float[bytes.Length / sizeof(float)];
            for (var i = 0; i < vector.Length; i++)
                vector[i] = System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(i * sizeof(float)));
            var key = (new ItemOwner(reader.GetString(0), reader.GetString(1)), reader.GetString(2));
            if (!vectors.TryGetValue(key, out var list))
                vectors[key] = list = [];
            list.Add(new OldVector(reader.GetString(3), reader.GetString(4), reader.GetString(5), vector));
        }

        return vectors;
    }

    private static List<(ItemOwner Owner, string Cursor)> ReadCursors(SqliteConnection connection)
    {
        var cursors = new List<(ItemOwner, string)>();
        using var read = connection.CreateCommand();
        read.CommandText = "SELECT person, plugin, cursor FROM file_index_state WHERE cursor IS NOT NULL;";
        using var reader = read.ExecuteReader();
        while (reader.Read())
            cursors.Add((new ItemOwner(reader.GetString(0), reader.GetString(1)), reader.GetString(2)));
        return cursors;
    }
}
