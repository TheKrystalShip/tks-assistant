using FluentAssertions;

using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Tests;

/// <summary>
/// <see cref="SqliteFileIndexStore"/> over a throwaway temp DB: a row a file under the agent and the person, a file read
/// again when its version changes unless the person wrote its description, rows that follow the mount, the full-text
/// index with bare numbers as words, vectors that stand for the row only while it is what they were made from, and
/// durability across a new instance.
/// </summary>
public sealed class SqliteFileIndexStoreTests : IDisposable
{
    private const string Agent = "pocket";
    private const string Una = "una";

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"kgsm-file-index-{Guid.NewGuid():N}.db");

    private SqliteFileIndexStore Create() => new(Options.Create(new ConversationOptions { DatabasePath = _dbPath }));

    public void Dispose()
    {
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            try { File.Delete(_dbPath + suffix); } catch { /* best-effort temp cleanup */ }
    }

    private static FileIndexEntry Picture(string path, string version = "1", string? day = "2026-11-20") =>
        new(path, version, "picture", "image/png", day, "Girona", 1000);

    private static Task Apply(IFileIndexStore store, params FileIndexEntry[] changed) =>
        store.ApplyAsync(Una, Agent, changed, [], null);

    [Fact]
    public async Task A_page_of_changes_adds_rows_updates_them_and_keeps_the_cursor_and_the_rows_newest_first()
    {
        var store = Create();

        var first = await store.ApplyAsync(
            Una, Agent, [Picture("DCIM/a.png", day: "2026-11-01"), Picture("DCIM/b.png", day: "2026-11-20"), Picture("DCIM/c.png", day: null)], [], "c1");
        var again = await store.ApplyAsync(Una, Agent, [Picture("DCIM/a.png", day: "2026-11-02")], [], null);

        first.Should().Be((3, 0));
        again.Should().Be((0, 0), "the same version is not read again; only what the mount says of it moves");
        (await store.CursorAsync(Una, Agent)).Should().Be("c1", "a page that gives no cursor leaves it");
        (await store.ListAsync(Una, Agent, null)).Select(r => r.Path).Should().Equal("DCIM/b.png", "DCIM/a.png", "DCIM/c.png");
        (await store.GetAsync(Una, Agent, "DCIM/a.png"))!.Day.Should().Be("2026-11-02");
    }

    [Fact]
    public async Task A_list_carries_the_text_of_the_kinds_asked_for_and_leaves_the_rest_out()
    {
        var store = Create();
        await Apply(store, Picture("a.png"), new FileIndexEntry("b.pdf", "1", "document"));
        await store.SetTextAsync(Una, Agent, "a.png", "a dog", "reader", "e2b", "h");
        await store.SetTextAsync(Una, Agent, "b.pdf", "a very long document", "document", null, "h");

        var pictures = await store.ListAsync(Una, Agent, ["picture"]);
        var none = await store.ListAsync(Una, Agent);

        pictures.ToDictionary(r => r.Path, r => r.Text).Should().Equal(new Dictionary<string, string?> { ["a.png"] = "a dog", ["b.pdf"] = null });
        none.Should().OnlyContain(r => r.Text == null && r.TextBy != null, "a row still says who wrote its text");
    }

    [Fact]
    public async Task A_path_the_mount_no_longer_holds_loses_its_row_its_vectors_and_its_words()
    {
        var store = Create();
        await Apply(store, new FileIndexEntry("Documents/policy.pdf", "1", "document"));
        await store.SetTextAsync(Una, Agent, "Documents/policy.pdf", "policy number 77441", "document", null, "h1");
        await store.SetVectorAsync(Una, Agent, "Documents/policy.pdf", FileVectorKinds.Text, new FileVector("Documents/policy.pdf", "m", "h1", [1f, 0f]));

        var removed = await store.ApplyAsync(Una, Agent, [], ["Documents/policy.pdf", "never/there.pdf"], null);

        removed.Should().Be((0, 1));
        (await store.GetAsync(Una, Agent, "Documents/policy.pdf")).Should().BeNull();
        (await store.VectorsAsync(Una, Agent, FileVectorKinds.Text, "m")).Should().BeEmpty();
        (await store.SearchAsync(Una, Agent, ["77441"], 5)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_changed_version_clears_what_was_read_but_never_a_description_the_person_wrote()
    {
        var store = Create();
        await Apply(store, Picture("a.png"), Picture("b.png"));
        await store.SetTextAsync(Una, Agent, "a.png", "a boarding pass", "reader", "e2b", "h-a");
        await store.SetTextAsync(Una, Agent, "b.png", "our dog Luna", "person", null, "h-b");
        foreach (var path in new[] { "a.png", "b.png" })
            await store.SetVectorAsync(Una, Agent, path, FileVectorKinds.Picture, new FileVector(path, "m", "1", [1f, 0f]));

        var changed = await store.ApplyAsync(Una, Agent, [Picture("a.png", "2"), Picture("b.png", "2")], [], null);

        changed.Should().Be((2, 0));
        var a = (await store.GetAsync(Una, Agent, "a.png"))!;
        (a.Text, a.TextBy, a.TextModel, a.EmbedHash).Should().Be((null, null, null, null));
        var b = (await store.GetAsync(Una, Agent, "b.png"))!;
        (b.Text, b.TextBy).Should().Be(("our dog Luna", "person"));
        (await store.VectorHashesAsync(Una, Agent, FileVectorKinds.Picture, "m")).Should().BeEmpty("a picture's vector is of the file it was made from");
        (await store.SearchAsync(Una, Agent, ["boarding"], 5)).Should().BeEmpty();
        (await store.SearchAsync(Una, Agent, ["luna"], 5)).Should().Equal("b.png");
    }

    [Fact]
    public async Task The_full_text_index_matches_names_and_text_with_bare_numbers_as_words_and_folds_accents()
    {
        var store = Create();
        await Apply(store, Picture("Screenshots/shot-1.png"), Picture("Screenshots/shot-2.png"), new FileIndexEntry("Documents/seguro-coche.pdf", "1", "document"));
        await store.SetTextAsync(Una, Agent, "Screenshots/shot-1.png", "Booking reference 4721 for Girona", "reader", "e2b", "h");
        await store.SetTextAsync(Una, Agent, "Screenshots/shot-2.png", "Supermarket receipt, total 18.40", "reader", "e2b", "h");
        await store.SetTextAsync(Una, Agent, "Documents/seguro-coche.pdf", "Póliza del seguro", "document", null, "h");

        (await store.SearchAsync(Una, Agent, ["4721"], 5)).Should().Equal("Screenshots/shot-1.png");
        (await store.SearchAsync(Una, Agent, ["poliza"], 5)).Should().Equal("Documents/seguro-coche.pdf");
        (await store.SearchAsync(Una, Agent, ["seguro"], 5)).Should().Equal(["Documents/seguro-coche.pdf"], "a file is found by its name too");
        (await store.SearchAsync(Una, Agent, ["receipt", "4721"], 5)).Should().BeEquivalentTo("Screenshots/shot-1.png", "Screenshots/shot-2.png");
        (await store.SearchAsync(Una, Agent, ["4721"], 5)).Should().NotContain("Screenshots/shot-2.png");
        (await store.SearchAsync("otto", Agent, ["4721"], 5)).Should().BeEmpty("an index is one person's");
        (await store.SearchAsync(Una, "other", ["4721"], 5)).Should().BeEmpty("and one agent's");
    }

    [Fact]
    public async Task A_text_vector_stands_for_its_row_only_while_the_text_is_what_it_was_made_from()
    {
        var store = Create();
        await Apply(store, Picture("a.png"));
        await store.SetTextAsync(Una, Agent, "a.png", "first reading", "reader", "e2b", "h1");
        await store.SetVectorAsync(Una, Agent, "a.png", FileVectorKinds.Text, new FileVector("a.png", "m", "h1", [0f, 1f]));
        (await store.VectorsAsync(Una, Agent, FileVectorKinds.Text, "m")).Should().ContainSingle().Which.Vector.Should().Equal(0f, 1f);

        await store.SetTextAsync(Una, Agent, "a.png", "second reading", "reader", "e2b", "h2");

        (await store.VectorsAsync(Una, Agent, FileVectorKinds.Text, "m")).Should().BeEmpty("the row's text moved on");
        (await store.VectorHashesAsync(Una, Agent, FileVectorKinds.Text, "m")).Should().Equal(new Dictionary<string, string> { ["a.png"] = "h1" });
        (await store.VectorsAsync(Una, Agent, FileVectorKinds.Text, "another-model")).Should().BeEmpty("vectors of different models are never compared");
    }

    [Fact]
    public async Task Reading_again_clears_what_a_reader_wrote_and_leaves_the_persons_words_unless_asked()
    {
        var store = Create();
        await Apply(store, Picture("a.png"), Picture("b.png"), Picture("c.png"));
        await store.SetTextAsync(Una, Agent, "a.png", "read", "reader", "e2b", "h");
        await store.SetTextAsync(Una, Agent, "b.png", "mine", "person", null, "h");
        await store.SetTextAsync(Una, Agent, "c.png", null, "none", null, null);

        var all = await store.ResetTextAsync(Una, Agent, null, includingPerson: false);

        all.Should().Be(2);
        (await store.GetAsync(Una, Agent, "a.png"))!.TextBy.Should().BeNull();
        (await store.GetAsync(Una, Agent, "c.png"))!.TextBy.Should().BeNull("a deleted description is read again when the person asks for everything");
        (await store.GetAsync(Una, Agent, "b.png"))!.Text.Should().Be("mine");
        (await store.ResetTextAsync(Una, Agent, "b.png", includingPerson: true)).Should().Be(1);
    }

    [Fact]
    public async Task Deleting_the_index_removes_every_row_vector_and_the_cursor_of_that_person_alone()
    {
        var store = Create();
        await store.ApplyAsync(Una, Agent, [Picture("a.png")], [], "c1");
        await store.ApplyAsync("otto", Agent, [Picture("b.png")], [], "c2");
        await store.SetVectorAsync(Una, Agent, "a.png", FileVectorKinds.Picture, new FileVector("a.png", "m", "1", [1f]));

        var deleted = await store.DeleteAllAsync(Una, Agent);

        deleted.Should().Be(1);
        (await store.CountAsync(Una, Agent)).Should().Be(0);
        (await store.CursorAsync(Una, Agent)).Should().BeNull();
        (await store.VectorHashesAsync(Una, Agent, FileVectorKinds.Picture, "m")).Should().BeEmpty();
        (await store.CountAsync("otto", Agent)).Should().Be(1);
        (await store.CursorAsync("otto", Agent)).Should().Be("c2");
    }

    [Fact]
    public async Task What_the_index_holds_survives_a_new_instance()
    {
        var first = Create();
        await first.ApplyAsync(Una, Agent, [Picture("a.png")], [], "c1");
        await first.SetTextAsync(Una, Agent, "a.png", "a dog on a beach", "reader", "e2b", "h");

        var second = Create();

        (await second.GetAsync(Una, Agent, "a.png"))!.Text.Should().Be("a dog on a beach");
        (await second.CursorAsync(Una, Agent)).Should().Be("c1");
        (await second.SearchAsync(Una, Agent, ["beach"], 5)).Should().Equal("a.png");
    }
}
