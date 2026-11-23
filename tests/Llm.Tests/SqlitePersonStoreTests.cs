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

    private SqlitePersonStore Create(int maxSituations = 12) => new(
        Options.Create(new ConversationOptions { DatabasePath = _dbPath }),
        Options.Create(new PersonOptions { MaxSituations = maxSituations }));

    public void Dispose()
    {
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            try { File.Delete(_dbPath + suffix); } catch { /* best-effort temp cleanup */ }
    }

    private static PersonFactRecord Fact(string key, string? value, IReadOnlyList<PersonEntryRecord>? entries = null, string plugin = "tests") =>
        new(key, value, entries, DateTimeOffset.UtcNow, "c1", plugin);

    private static SituationRecord Situation(string key, string text, int day = 1, DateOnly? ends = null) =>
        new(key, text, new DateTimeOffset(2026, 10, day, 9, 0, 0, TimeSpan.Zero), ends, null, "c1", "tests");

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
    public async Task Situations_AreListedNewestFirst_AndEndingOneAnswersItAsItStood()
    {
        var store = Create();
        await store.WriteSituationAsync("alice", Situation("car", "The car is in the garage.", day: 1, ends: new DateOnly(2026, 10, 20)));
        await store.WriteSituationAsync("alice", Situation("knee", "Bad knee.", day: 5));

        (await store.ListSituationsAsync("alice")).Select(s => s.Key).Should().Equal("knee", "car");
        (await store.ListSituationsAsync("alice")).Last().Ends.Should().Be(new DateOnly(2026, 10, 20));

        var ended = await store.EndSituationAsync("alice", "car");
        ended!.Text.Should().Be("The car is in the garage.");
        (await store.EndSituationAsync("alice", "car")).Should().BeNull();
        (await store.ListSituationsAsync("alice")).Select(s => s.Key).Should().Equal("knee");
    }

    [Fact]
    public async Task ANewSituationPastTheCap_IsRefused_AndARewriteGoesThrough()
    {
        var store = Create(maxSituations: 1);
        (await store.WriteSituationAsync("alice", Situation("car", "In the garage."))).Should().BeTrue();

        (await store.WriteSituationAsync("alice", Situation("holiday", "Away."))).Should().BeFalse();
        (await store.WriteSituationAsync("alice", Situation("car", "Still in the garage."))).Should().BeTrue();
        (await store.ListSituationsAsync("alice")).Single().Text.Should().Be("Still in the garage.");
    }

    [Fact]
    public async Task TheStoreSharesTheConversationStoresFile_AndKeepsWhatItHeldAcrossARestart()
    {
        var memories = new SqliteMemoryStore(
            Options.Create(new ConversationOptions { DatabasePath = _dbPath }), Options.Create(new MemoryOptions()));
        await memories.WriteAsync("alice", new MemoryRecord("k", "s", "", DateTimeOffset.UtcNow, null, "tests"));
        await Create().WriteFactAsync("alice", Fact("name", "Alice"));

        (await Create().ListFactsAsync("alice")).Single().Value.Should().Be("Alice");
        (await memories.ListAsync("alice")).Should().ContainSingle();
    }
}
