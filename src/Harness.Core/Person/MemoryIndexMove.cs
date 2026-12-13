using System.Globalization;
using System.Text;

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

using TheKrystalShip.Embedding;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Person;

/// <summary>
/// Moves a database's memory into the engine's index, once (<c>harness_memory_index</c> records that it ran): every entry
/// that stands is written as its item, and the harness's own search tables of an earlier version (<c>memory_search</c>,
/// its words, and <c>memory_vectors</c>, one vector per entry and model) are dropped in the same transaction. A
/// deployment that keeps its vectors (<see cref="HarnessOptions.KeepVectorsOnIndexMove"/>, an app's, where embedding
/// again takes hours on battery) keeps each entry's vector when it is still of what the entry says and the entry is one
/// passage of that text, the current model's before another's; every other passage waits to be embedded.
/// </summary>
internal static class MemoryIndexMove
{
    /// <summary>The most characters of an entry's text the old tables' vectors were made of.</summary>
    private const int OldDocumentChars = 2000;

    /// <param name="model">The model the host embeds with now, whose old vectors are kept first; null for none.</param>
    public static void Run(string databasePath, IMemoryStore memories, EmbeddingEngine engine, string? model, bool keepVectors, ILogger logger)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, DefaultTimeout = 5 }.ToString());
        connection.Open();
        if (Moved(connection))
            return;

        var current = ModelFamily.Resolve(model)?.VectorId(model!);
        var entries = new List<(string Person, MemoryRecord Memory)>();
        var kept = 0;
        // Every write of the store waits for the engine's lock, so what is listed under it is what stands.
        engine.WriteLock.Wait();
        try
        {
            var vectors = keepVectors && Exists(connection, "memory_vectors") ? ReadVectors(connection) : [];
            // The store's calls complete before they return.
            foreach (var (person, agent) in memories.OwnersAsync().GetAwaiter().GetResult())
                entries.AddRange(memories.ListAsync(person, agent).GetAwaiter().GetResult().Select(m => (person, m)));

            engine.PrepareConnection(connection);
            using var transaction = connection.BeginTransaction(deferred: false);
            foreach (var (person, memory) in entries)
            {
                var item = MemoryIndex.Item(person, memory);
                engine.WriteItem(connection, transaction, item);
                if (!vectors.TryGetValue((person, memory.Plugin, memory.Key), out var held))
                    continue;
                var (title, text) = OldDocument(memory);
                var hash = OldHash(title, text);
                if (held.OrderByDescending(v => ModelFamily.Resolve(v.Model)?.VectorId(v.Model) == current).Any(v => v.Hash == hash
                        && EmbeddingEngine.KeepItemVector(connection, transaction, item.Kind, item.Owner, item.Key, v.Model, v.Vector, title, text)))
                    kept++;
            }

            using (var finish = connection.CreateCommand())
            {
                finish.Transaction = transaction;
                finish.CommandText = """
                    DROP TABLE IF EXISTS memory_search;
                    DROP TABLE IF EXISTS memory_vectors;
                    CREATE TABLE IF NOT EXISTS harness_memory_index (moved_at TEXT NOT NULL);
                    INSERT INTO harness_memory_index (moved_at) VALUES (datetime('now'));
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
        if (entries.Count > 0)
            logger.LogInformation(
            "The memory's {Entries} entries moved into the engine's index; {Kept} kept their vectors and the rest wait to be embedded",
            entries.Count, kept);
    }

    private static bool Moved(SqliteConnection connection)
    {
        if (!Exists(connection, "harness_memory_index"))
            return false;
        using var probe = connection.CreateCommand();
        probe.CommandText = "SELECT COUNT(*) FROM harness_memory_index;";
        return Convert.ToInt32(probe.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;
    }

    private static bool Exists(SqliteConnection connection, string table)
    {
        using var probe = connection.CreateCommand();
        probe.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name = $name;";
        probe.Parameters.AddWithValue("$name", table);
        return Convert.ToInt32(probe.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;
    }

    private static Dictionary<(string Person, string Agent, string Key), List<(string Model, string Hash, float[] Vector)>> ReadVectors(SqliteConnection connection)
    {
        var vectors = new Dictionary<(string, string, string), List<(string, string, float[])>>();
        using var read = connection.CreateCommand();
        read.CommandText = "SELECT person, plugin, memory_key, model, text_hash, vector FROM memory_vectors;";
        using var reader = read.ExecuteReader();
        while (reader.Read())
        {
            var bytes = (byte[])reader.GetValue(5);
            var vector = new float[bytes.Length / sizeof(float)];
            for (var i = 0; i < vector.Length; i++)
                vector[i] = System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(i * sizeof(float)));
            var key = (reader.GetString(0), reader.GetString(1), reader.GetString(2));
            if (!vectors.TryGetValue(key, out var list))
                vectors[key] = list = [];
            list.Add((reader.GetString(3), reader.GetString(4), vector));
        }

        return vectors;
    }

    // What the old tables' vector of an entry was made of: its summary as the title, and its text (its summary when it is
    // private or has none), cut to the old length.
    private static (string Title, string Text) OldDocument(MemoryRecord memory)
    {
        var text = memory.Private || memory.Body.Length == 0 ? memory.Summary : memory.Body;
        return (memory.Summary, text.Length > OldDocumentChars ? text[..OldDocumentChars] : text);
    }

    // The old tables' hash of what a vector was made of: FNV-1a over its title and text.
    private static string OldHash(string title, string text)
    {
        var hash = 14695981039346656037UL;
        foreach (var b in Encoding.UTF8.GetBytes($"{title}\n{text}"))
        {
            hash ^= b;
            hash *= 1099511628211UL;
        }

        return hash.ToString("x16", CultureInfo.InvariantCulture);
    }
}
