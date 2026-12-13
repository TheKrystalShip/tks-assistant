using System.Globalization;

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

using TheKrystalShip.Embedding;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Person;

/// <summary>
/// Moves a database's memory into the engine's index, once (<c>harness_memory_index</c> records that it ran): every entry
/// that stands is written as its item, and the harness's own search tables of an earlier version (<c>memory_search</c>,
/// its words, and <c>memory_vectors</c>, one vector per entry and model) are dropped in the same transaction. Every
/// passage waits to be embedded.
/// </summary>
internal static class MemoryIndexMove
{
    public static void Run(string databasePath, IMemoryStore memories, EmbeddingEngine engine, ILogger logger)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, DefaultTimeout = 5 }.ToString());
        connection.Open();
        if (Moved(connection))
            return;

        var entries = new List<(string Person, MemoryRecord Memory)>();
        // Every write of the store waits for the engine's lock, so what is listed under it is what stands.
        engine.WriteLock.Wait();
        try
        {
            // The store's calls complete before they return.
            foreach (var (person, agent) in memories.OwnersAsync().GetAwaiter().GetResult().Where(o => !MemoryOwners.IsKnowledge(o.Person)))
                entries.AddRange(memories.ListAsync(person, agent).GetAwaiter().GetResult().Select(m => (person, m)));

            engine.PrepareConnection(connection);
            using var transaction = connection.BeginTransaction(deferred: false);
            foreach (var (person, memory) in entries)
            {
                var item = MemoryIndex.Item(person, memory);
                engine.WriteItem(connection, transaction, item);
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
            logger.LogInformation("The memory's {Entries} entries moved into the engine's index and wait to be embedded", entries.Count);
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
}
