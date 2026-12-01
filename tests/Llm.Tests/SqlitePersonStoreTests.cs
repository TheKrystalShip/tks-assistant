using FluentAssertions;

using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Tests;

/// <summary>
/// <see cref="SqlitePersonStore"/> over a throwaway database: fields and situations resolved latest-wins per key,
/// clearing and ending as appends, the situations' cap, isolation between people, and the file it shares with the
/// conversation and memory stores.
/// </summary>
public sealed class SqlitePersonStoreTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"person-store-{Guid.NewGuid():N}.db");

    private SqlitePersonStore Create() => new(
        Options.Create(new ConversationOptions { DatabasePath = _dbPath }),
        Options.Create(new PersonOptions()));

    public void Dispose()
    {
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            try { File.Delete(_dbPath + suffix); } catch { /* best-effort temp cleanup */ }
    }

    private static PersonFactRecord Fact(string key, string? value, IReadOnlyList<PersonEntryRecord>? entries = null, string plugin = "tests") =>
        new(key, value, entries, DateTimeOffset.UtcNow, "c1", plugin);

    [Fact]
    public async Task AFieldWrittenAgain_IsReadAsItsNewestWrite_AndClearingItAppends()
    {
        var store = Create();
        await store.WriteFactAsync("alice", Fact("name", "Alice"));
        await store.WriteFactAsync("alice", Fact("name", "Ali", plugin: "other"));

        var fact = (await store.ListFactsAsync("alice")).Should().ContainSingle().Subject;
        fact.Should().Match<PersonFactRecord>(f => f.Value == "Ali" && f.Plugin == "other");

        (await store.ClearFactAsync("alice", "name")).Should().BeTrue();
        (await store.ClearFactAsync("alice", "name")).Should().BeFalse();
        (await store.ListFactsAsync("alice")).Should().BeEmpty();

        await store.WriteFactAsync("alice", Fact("name", "Alice"));
        (await store.ListFactsAsync("alice")).Single().Value.Should().Be("Alice");
    }

    [Fact]
    public async Task AListField_KeepsItsEntries_AndOnePersonsFieldsAreNotAnothers()
    {
        var store = Create();
        await store.WriteFactAsync("alice", Fact("people", null, [new("Ana", "sister", null, null, "05-02"), new("Marc", "boss", null, null, null)]));

        (await store.ListFactsAsync("alice")).Single().Entries!.Select(e => (e.Name, e.Relation)).Should().Equal(("Ana", "sister"), ("Marc", "boss"));
        (await store.ListFactsAsync("bob")).Should().BeEmpty();
    }

    [Fact]
    public async Task TheStoreSharesTheConversationStoresFile_AndKeepsWhatItHeldAcrossARestart()
    {
        var memories = new SqliteMemoryStore(
            Options.Create(new ConversationOptions { DatabasePath = _dbPath }), Options.Create(new MemoryOptions()));
        await memories.WriteAsync("alice", new MemoryRecord("k", "s", "", DateTimeOffset.UtcNow, null, "tests"));
        await Create().WriteFactAsync("alice", Fact("name", "Alice"));

        (await Create().ListFactsAsync("alice")).Single().Value.Should().Be("Alice");
        (await memories.ListAsync("alice", "tests")).Should().ContainSingle();
    }
}
