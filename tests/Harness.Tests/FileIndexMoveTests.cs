using System.Globalization;
using System.Text;

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

using TheKrystalShip.Harness.Files;

using EmbeddingEngine = TheKrystalShip.Embedding.EmbeddingEngine;
using EmbeddingPriority = TheKrystalShip.Embedding.EmbeddingPriority;
using ITextEmbedder = TheKrystalShip.Embedding.ITextEmbedder;
using ItemOwner = TheKrystalShip.Embedding.ItemOwner;
using MountAnswer = TheKrystalShip.Embedding.MountAnswer<TheKrystalShip.Embedding.MountChanges>;
using SqliteConnectionFactory = TheKrystalShip.Embedding.SqliteConnectionFactory;
using TextAuthors = TheKrystalShip.Embedding.TextAuthors;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// A database whose mounts' index the harness kept in tables of its own, moved into the engine's index once: every row
/// with its text and who wrote it, its cursor, and the vectors a deployment that keeps them keeps.
/// </summary>
public sealed class FileIndexMoveTests : IDisposable
{
    private const string Model = "embeddinggemma-2-text-vision-440m";
    private static readonly ItemOwner Una = new("user-1", "pocket");

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"file-move-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            File.Delete(_path + suffix);
    }

    /// <summary>An embedder that counts what it embeds.</summary>
    private sealed class CountingEmbedder : ITextEmbedder
    {
        public int Texts { get; private set; }

        public int Pictures { get; private set; }

        public string? Model => FileIndexMoveTests.Model;

        public bool EmbedsPictures { get; init; } = true;

        public Task<IReadOnlyList<float[]>?> EmbedAsync(IReadOnlyList<string> texts, EmbeddingPriority priority, CancellationToken cancellationToken)
        {
            Texts += texts.Count;
            return Task.FromResult<IReadOnlyList<float[]>?>([.. texts.Select(_ => (float[])[1f, .. new float[767]])]);
        }

        public Task<float[]?> EmbedPictureAsync(string mimeType, byte[] bytes, CancellationToken cancellationToken)
        {
            Pictures++;
            return Task.FromResult<float[]?>([0f, 1f, .. new float[766]]);
        }
    }

    /// <summary>A mount that reports nothing new since the cursor it was last asked from.</summary>
    private sealed class QuietMount : TheKrystalShip.Embedding.IMountSource
    {
        public List<string?> Cursors { get; } = [];

        public Task<MountAnswer> ChangesAsync(string? cursor, int limit, CancellationToken cancellationToken)
        {
            Cursors.Add(cursor);
            return Task.FromResult(MountAnswer.Of(new TheKrystalShip.Embedding.MountChanges([], [], cursor, false)));
        }

        public Task<TheKrystalShip.Embedding.MountAnswer<TheKrystalShip.Embedding.MountBytes>> BytesAsync(string path, CancellationToken cancellationToken) =>
            Task.FromResult(TheKrystalShip.Embedding.MountAnswer<TheKrystalShip.Embedding.MountBytes>.Failed("not here"));

        public Task<TheKrystalShip.Embedding.MountAnswer<string>> ContentAsync(string path, CancellationToken cancellationToken) =>
            Task.FromResult(TheKrystalShip.Embedding.MountAnswer<string>.Failed("not here"));
    }

    private static string Hash(string title, string text)
    {
        var hash = 14695981039346656037UL;
        foreach (var b in Encoding.UTF8.GetBytes($"{title}\n{(text.Length > 2000 ? text[..2000] : text)}"))
        {
            hash ^= b;
            hash *= 1099511628211UL;
        }

        return hash.ToString("x16", CultureInfo.InvariantCulture);
    }

    private static byte[] Vector(int dimension)
    {
        var bytes = new byte[768 * sizeof(float)];
        System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(dimension * sizeof(float)), 1f);
        return bytes;
    }

    // The old tables, as the harness kept them: a picture the person described, a picture the reader described and a text
    // file, each with its vectors of what it holds, and the cursor.
    private void OldDatabase()
    {
        using var connection = new SqliteConnection($"Data Source={_path}");
        connection.Open();
        using var create = connection.CreateCommand();
        create.CommandText = """
            CREATE TABLE file_index (person TEXT, plugin TEXT, path TEXT, version TEXT, kind TEXT, mime TEXT, day TEXT, place TEXT,
                size INTEGER, text TEXT, text_by TEXT, text_model TEXT, embed_hash TEXT, failed TEXT, text_at TEXT, PRIMARY KEY (person, plugin, path));
            CREATE TABLE file_index_vectors (person TEXT, plugin TEXT, path TEXT, vkind TEXT, model TEXT, text_hash TEXT, vector BLOB,
                PRIMARY KEY (person, plugin, path, vkind, model));
            CREATE TABLE file_index_state (person TEXT, plugin TEXT, cursor TEXT, PRIMARY KEY (person, plugin));
            CREATE VIRTUAL TABLE file_index_search USING fts5(name, text, person UNINDEXED, plugin UNINDEXED, path UNINDEXED);
            INSERT INTO file_index_state VALUES ('user-1', 'pocket', 'c42');
            """;
        create.ExecuteNonQuery();

        void Row(string path, string kind, string? text, string? by)
        {
            using var insert = connection.CreateCommand();
            insert.CommandText = "INSERT INTO file_index VALUES ('user-1', 'pocket', $p, 'v1', $k, NULL, '2026-11-20', 'Girona', 6, $t, $b, NULL, $h, NULL, NULL);";
            insert.Parameters.AddWithValue("$p", path);
            insert.Parameters.AddWithValue("$k", kind);
            insert.Parameters.AddWithValue("$t", (object?)text ?? DBNull.Value);
            insert.Parameters.AddWithValue("$b", (object?)by ?? DBNull.Value);
            insert.Parameters.AddWithValue("$h", text is null ? DBNull.Value : Hash(path[(path.LastIndexOf('/') + 1)..], text));
            insert.ExecuteNonQuery();
        }

        void Kept(string path, string vkind, string hash, int dimension)
        {
            using var insert = connection.CreateCommand();
            insert.CommandText = "INSERT INTO file_index_vectors VALUES ('user-1', 'pocket', $p, $k, $m, $h, $v);";
            insert.Parameters.AddWithValue("$p", path);
            insert.Parameters.AddWithValue("$k", vkind);
            insert.Parameters.AddWithValue("$m", Model);
            insert.Parameters.AddWithValue("$h", hash);
            insert.Parameters.AddWithValue("$v", Vector(dimension));
            insert.ExecuteNonQuery();
        }

        Row("DCIM/luna.png", "picture", "Luna on the beach", TextAuthors.Person);
        Row("DCIM/ticket.png", "picture", "a cinema ticket\nSALA 3", TextAuthors.Reader);
        Row("Notes/trip.txt", "file", "Boarding at gate B12.", TextAuthors.Document);
        Kept("DCIM/luna.png", "picture", "v1", 1);
        Kept("DCIM/luna.png", "text", Hash("luna.png", "Luna on the beach"), 2);
        Kept("DCIM/ticket.png", "picture", "v1", 3);
        Kept("DCIM/ticket.png", "text", Hash("ticket.png", "a cinema ticket\nSALA 3"), 4);
        Kept("Notes/trip.txt", "text", Hash("trip.txt", "Boarding at gate B12."), 5);
    }

    [Fact]
    public async Task Every_row_moves_with_its_text_author_and_cursor_and_a_phone_keeps_every_vector()
    {
        OldDatabase();
        var embedder = new CountingEmbedder();
        using var engine = new EmbeddingEngine(new SqliteConnectionFactory(_path), embedder);
        var mount = new QuietMount();

        FileIndexMove.Run(_path, engine, Model, keepVectors: true, NullLogger.Instance);
        await engine.Mounts.SyncAsync(Una, mount, 100);
        await engine.Mounts.EmbedAsync(Una, mount, 64);

        mount.Cursors.Should().Equal("c42");
        engine.Mounts.Row(Una, "DCIM/luna.png").Value!.Should().Match<TheKrystalShip.Embedding.MountRow>(r =>
            r.TextBy == TextAuthors.Person && r.Text == "Luna on the beach" && r.Embedded);
        engine.Mounts.Row(Una, "DCIM/ticket.png").Value!.TextBy.Should().Be(TextAuthors.Reader);
        engine.Mounts.Row(Una, "Notes/trip.txt").Value!.Kind.Should().Be(TheKrystalShip.Embedding.FileKinds.Text);
        (embedder.Texts, embedder.Pictures).Should().Be((0, 0), "every vector was of what its file holds");
        var hits = await engine.Mounts.SearchAsync(new TheKrystalShip.Embedding.MountSearchRequest(Una, "cinema ticket", 3));
        hits.Should().Contain(h => h.Path == "DCIM/ticket.png" && h.What == "a cinema ticket");
    }

    [Fact]
    public async Task A_host_moves_the_rows_and_embeds_again_and_the_move_runs_once()
    {
        OldDatabase();
        // A host's model embeds no pictures: the files' names and texts are what it embeds again.
        var embedder = new CountingEmbedder { EmbedsPictures = false };
        using var engine = new EmbeddingEngine(new SqliteConnectionFactory(_path), embedder);
        var mount = new QuietMount();

        FileIndexMove.Run(_path, engine, Model, keepVectors: false, NullLogger.Instance);
        await engine.Mounts.EmbedAsync(Una, mount, 64);
        await engine.Mounts.DeleteAsync(Una);
        FileIndexMove.Run(_path, engine, Model, keepVectors: false, NullLogger.Instance);

        embedder.Texts.Should().Be(3, "each file's name and text is embedded again");
        engine.Mounts.Count(Una).Should().Be(0, "a database already moved is not moved again");
    }
}
