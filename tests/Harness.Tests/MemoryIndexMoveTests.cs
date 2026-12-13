using System.Globalization;
using System.Text;

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using TheKrystalShip.Harness.Person;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Models;

using EmbeddingEngine = TheKrystalShip.Embedding.EmbeddingEngine;
using EmbeddingPriority = TheKrystalShip.Embedding.EmbeddingPriority;
using ITextEmbedder = TheKrystalShip.Embedding.ITextEmbedder;
using ItemOwner = TheKrystalShip.Embedding.ItemOwner;
using SqliteConnectionFactory = TheKrystalShip.Embedding.SqliteConnectionFactory;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// A database whose memory the harness searched in tables of its own, moved into the engine's index once: every entry
/// that stands indexed, the old tables dropped, and the vectors kept by a deployment that keeps them.
/// </summary>
public sealed class MemoryIndexMoveTests : IDisposable
{
    private const string Model = "embeddinggemma-2-text-270m";
    private const string Una = "user-1";

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"memory-move-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            File.Delete(_path + suffix);
    }

    /// <summary>An embedder that counts what it embeds; every text the same direction.</summary>
    private sealed class CountingEmbedder : ITextEmbedder
    {
        public List<string> Texts { get; } = [];

        public string? Model => MemoryIndexMoveTests.Model;

        public Task<IReadOnlyList<float[]>?> EmbedAsync(IReadOnlyList<string> texts, EmbeddingPriority priority, CancellationToken cancellationToken)
        {
            Texts.AddRange(texts);
            return Task.FromResult<IReadOnlyList<float[]>?>([.. texts.Select(_ => (float[])[1f, .. new float[767]])]);
        }
    }

    private static MemoryRecord Entry(string key, string summary, string body) =>
        new(key, summary, body, DateTimeOffset.UnixEpoch, null, "kgsm", Always: false);

    // A database as the harness left it before the engine held its index: the entries, and the old search and vector
    // tables beside them, each entry's vector of what it says.
    private SqliteMemoryStore OldDatabase(params MemoryRecord[] entries) => OldDatabase(true, entries);

    private SqliteMemoryStore OldDatabase(bool oldTables, params MemoryRecord[] entries)
    {
        var store = new SqliteMemoryStore(Options.Create(new ConversationOptions { DatabasePath = _path }));
        foreach (var entry in entries)
            store.WriteAsync(Una, entry).GetAwaiter().GetResult();

        if (!oldTables)
            return store;
        using var connection = new SqliteConnection($"Data Source={_path}");
        connection.Open();
        using (var create = connection.CreateCommand())
        {
            create.CommandText = """
                CREATE VIRTUAL TABLE memory_search USING fts5(summary, body, person UNINDEXED, plugin UNINDEXED, memory_key UNINDEXED);
                CREATE TABLE memory_vectors (person TEXT, plugin TEXT, memory_key TEXT, model TEXT, text_hash TEXT, vector BLOB,
                    PRIMARY KEY (person, plugin, memory_key, model));
                """;
            create.ExecuteNonQuery();
        }

        // Each entry has a vector of an earlier build too, written first, which is not the model the host runs now.
        foreach (var (entry, model) in entries.Select(e => (e, "embeddinggemma-2-q8_0")).Concat(entries.Select(e => (e, Model))))
        {
            var text = entry.Body.Length > 2000 ? entry.Body[..2000] : entry.Body;
            using var insert = connection.CreateCommand();
            insert.CommandText = "INSERT INTO memory_vectors VALUES ($p, 'kgsm', $k, $m, $h, $v);";
            insert.Parameters.AddWithValue("$p", Una);
            insert.Parameters.AddWithValue("$k", entry.Key);
            insert.Parameters.AddWithValue("$m", model);
            insert.Parameters.AddWithValue("$h", Hash(entry.Summary, text));
            var vector = new byte[768 * sizeof(float)];
            System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(vector, 1f);
            insert.Parameters.AddWithValue("$v", vector);
            insert.ExecuteNonQuery();
        }

        return store;
    }

    private static string Hash(string title, string text)
    {
        var hash = 14695981039346656037UL;
        foreach (var b in Encoding.UTF8.GetBytes($"{title}\n{text}"))
        {
            hash ^= b;
            hash *= 1099511628211UL;
        }

        return hash.ToString("x16", CultureInfo.InvariantCulture);
    }

    private int Tables(string name)
    {
        using var connection = new SqliteConnection($"Data Source={_path}");
        connection.Open();
        using var probe = connection.CreateCommand();
        probe.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name = $n;";
        probe.Parameters.AddWithValue("$n", name);
        return Convert.ToInt32(probe.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    [Fact]
    public async Task A_deployment_that_keeps_its_vectors_keeps_the_current_models_and_embeds_again_only_a_longer_entry()
    {
        var store = OldDatabase(
            Entry("flat", "Holiday flat", "WiFi CasaMar_5G, password gaviota."),
            Entry("manual", "Boiler manual", string.Join(' ', Enumerable.Repeat("Bleed the radiators before the winter starts.", 300))));
        var embedder = new CountingEmbedder();
        using var engine = new EmbeddingEngine(new SqliteConnectionFactory(_path), embedder);

        MemoryIndexMove.Run(_path, store, engine, Model, keepVectors: true, NullLogger.Instance);
        var waiting = engine.ItemsWaiting(new ItemOwner(Una, "kgsm"));
        await engine.EmbedItemsAsync();

        Tables("memory_search").Should().Be(0);
        Tables("memory_vectors").Should().Be(0);
        waiting.Should().BeGreaterThan(1, "the long entry, whose old vector was of its first 2,000 characters, waits passage by passage");
        embedder.Texts.Should().NotContain(t => t.Contains("CasaMar", StringComparison.Ordinal), "the short entry kept the current model's vector");
        embedder.Texts.Should().Contain(t => t.Contains("radiators", StringComparison.Ordinal));
        engine.ItemsWaiting().Should().Be(0);
    }

    [Fact]
    public async Task A_deployment_that_embeds_again_keeps_no_vector_and_the_move_runs_once()
    {
        var store = OldDatabase(Entry("flat", "Holiday flat", "WiFi CasaMar_5G, password gaviota."));
        var embedder = new CountingEmbedder();
        using var engine = new EmbeddingEngine(new SqliteConnectionFactory(_path), embedder);

        MemoryIndexMove.Run(_path, store, engine, Model, keepVectors: false, NullLogger.Instance);
        var waiting = engine.ItemsWaiting();
        await engine.EmbedItemsAsync();
        using (var connection = new SqliteConnection($"Data Source={_path}"))
        {
            connection.Open();
            using var create = connection.CreateCommand();
            create.CommandText = "CREATE TABLE memory_search (summary TEXT);";
            create.ExecuteNonQuery();
        }

        MemoryIndexMove.Run(_path, store, engine, Model, keepVectors: false, NullLogger.Instance);

        waiting.Should().Be(1);
        embedder.Texts.Should().ContainSingle().Which.Should().Contain("CasaMar");
        Tables("memory_search").Should().Be(1, "a database already moved is not moved again");
    }

    [Fact]
    public void A_database_of_an_earlier_version_without_the_old_tables_has_its_entries_indexed()
    {
        var store = OldDatabase(false, Entry("flat", "Holiday flat", "WiFi CasaMar_5G, password gaviota."), Entry("car", "Car", "Blue Corsa."));
        using var engine = new EmbeddingEngine(new SqliteConnectionFactory(_path), new CountingEmbedder());

        MemoryIndexMove.Run(_path, store, engine, Model, keepVectors: true, NullLogger.Instance);

        engine.ItemsWaiting().Should().Be(2);
    }
}
