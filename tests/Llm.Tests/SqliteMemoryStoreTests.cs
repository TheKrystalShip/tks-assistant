using FluentAssertions;

using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Tests;

/// <summary>
/// <see cref="SqliteMemoryStore"/> over a throwaway temp DB: writes resolved latest-wins, forgetting that erases what a
/// key said, isolation between owners and agents, no cap, the index written in each write's own transaction, and
/// durability across a new instance ("restart").
/// </summary>
public sealed class SqliteMemoryStoreTests : IDisposable
{
    private readonly string _dbPath =
        Path.Combine(Path.GetTempPath(), $"kgsm-mem-store-{Guid.NewGuid():N}.db");

    private const string TestPlugin = "tests";

    private readonly RecordingIndex _index = new();

    private SyncMemoryStore Create() =>
        new(new SqliteMemoryStore(Options.Create(new ConversationOptions { DatabasePath = _dbPath }), index: _index));

    /// <summary>
    /// An index that keeps what it was given in the store's transaction once the store lets it go, and can refuse a
    /// write.
    /// </summary>
    private sealed class RecordingIndex : TheKrystalShip.Llm.Interfaces.IMemoryIndex
    {
        public void Left(
            Microsoft.Data.Sqlite.SqliteConnection connection, Microsoft.Data.Sqlite.SqliteTransaction transaction, string person, string agent,
            TheKrystalShip.Llm.Interfaces.MemoryLeft entry) =>
            Gone.Add(entry.Key);

        public IReadOnlyList<ReviewedMemory> ForgetTidied(string person, string agent, string words) => [];

        /// <summary>The keys whose text was told to leave where it was said.</summary>
        public List<string> Gone { get; } = [];

        private readonly Dictionary<(string, string, string), MemoryRecord> _committed = [];
        private readonly List<Action> _pending = [];

        public Dictionary<(string Person, string Agent, string Key), MemoryRecord> Held => new(_committed);

        public int Checkpoints { get; private set; }

        public bool Fail { get; set; }

        public IDisposable Hold() => new Committer(this);

        public void Prepare(Microsoft.Data.Sqlite.SqliteConnection connection)
        {
        }

        public bool Write(Microsoft.Data.Sqlite.SqliteConnection connection, Microsoft.Data.Sqlite.SqliteTransaction transaction, string person, MemoryRecord memory)
        {
            if (Fail)
                throw new InvalidOperationException("The index refused the write.");
            transaction.Should().NotBeNull();
            _pending.Add(() => _committed[(person, memory.Plugin, memory.Key)] = memory);
            return memory.Private;
        }

        public void Forget(Microsoft.Data.Sqlite.SqliteConnection connection, Microsoft.Data.Sqlite.SqliteTransaction transaction, string person, string agent, string key) =>
            _pending.Add(() => _committed.Remove((person, agent, key)));

        // Called only after the store committed.
        public void Checkpoint(Microsoft.Data.Sqlite.SqliteConnection connection) => Checkpoints++;

        private sealed class Committer(RecordingIndex index) : IDisposable
        {
            // The store's transaction ends inside the hold, so what a write left pending applies when the hold ends; a write
            // the index refused left nothing pending.
            public void Dispose()
            {
                foreach (var apply in index._pending)
                    apply();
                index._pending.Clear();
            }
        }
    }

    public void Dispose()
    {
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            try { File.Delete(_dbPath + suffix); } catch { /* best-effort temp cleanup */ }
    }

    private static MemoryRecord Memory(string key, string summary = "a summary", string body = "a body",
        string? origin = "web:alice:chat1", string plugin = TestPlugin) =>
        new(key, summary, body, DateTimeOffset.UtcNow, origin, plugin);

    [Fact]
    public void AKnowledgeSection_KeepsItsInfo_AndTheIndexIsToldWhetherItIsADraft()
    {
        var store = Create();
        var source = new KnowledgeCredit("Valheim guide", "https://example.org", "CC BY-NC-SA 3.0", "From the Valheim wiki");
        var draft = Memory("kn-valheim-join", "Valheim: friends cannot join", "Open the game port.", origin: null) with { Always = false };
        var info = new KnowledgeInfo(true, "Valheim", "Valheim guide", source, "wu-1", "kn-other", false, "The install steps.", KnowledgeWriters.Assistant);

        store.Write(MemoryOwners.Knowledge, draft with { Knowledge = info });

        _index.Held[(MemoryOwners.Knowledge, TestPlugin, "kn-valheim-join")].Knowledge!.Draft.Should().BeTrue("the index is told it is a draft");
        var kept = store.Get(MemoryOwners.Knowledge, TestPlugin, "kn-valheim-join")!;
        kept.Knowledge.Should().Be(info);
        kept.Always.Should().BeFalse();
        store.List(MemoryOwners.Knowledge, TestPlugin).Should().ContainSingle();

        store.Write(MemoryOwners.Knowledge, kept with { Knowledge = info with { Draft = false } });

        _index.Held[(MemoryOwners.Knowledge, TestPlugin, "kn-valheim-join")].Knowledge!.Draft.Should().BeFalse();
        store.Write("web:alice", Memory("a"));
        store.Get("web:alice", TestPlugin, "a")!.Knowledge.Should().BeNull();
    }

    [Fact]
    public void UnknownOwner_RemembersNothing()
    {
        var store = Create();
        store.List("web:nobody", TestPlugin).Should().BeEmpty();
        store.Get("web:nobody", TestPlugin, "anything").Should().BeNull();
        store.Count("web:nobody", TestPlugin).Should().Be(0);
    }

    [Fact]
    public void Owners_AreEachPersonAndAgentThatWroteAMemory_Once()
    {
        var store = Create();
        store.Owners().Should().BeEmpty();

        store.Write("web:alice", Memory("a"));
        store.Write("web:alice", Memory("b"));
        store.Write("web:alice", Memory("c", plugin: "other"));
        store.Write("web:bob", Memory("a"));

        store.Owners().Should().BeEquivalentTo([("web:alice", TestPlugin), ("web:alice", "other"), ("web:bob", TestPlugin)]);
    }

    [Fact]
    public void Write_RoundTrips()
    {
        var store = Create();
        store.Write("web:alice", Memory("factorio-for-tests", "Tests with Factorio.", "The long version."))
            .Should().BeTrue();

        var got = store.Get("web:alice", TestPlugin, "factorio-for-tests");
        got.Should().NotBeNull();
        got!.Summary.Should().Be("Tests with Factorio.");
        got.Body.Should().Be("The long version.");
        got.Origin.Should().Be("web:alice:chat1");
        store.List("web:alice", TestPlugin).Should().ContainSingle();
    }

    [Fact]
    public void APrivateEntry_KeepsItsSealedText_ReachesTheIndexByItsSummaryAlone_AndErasesWhatItsKeyHeldInClear()
    {
        var store = Create();
        store.Write("web:alice", Memory("policy", "Car insurance policy.", "Policy 998877 with Mapfre."));

        store.Write("web:alice", Memory("policy", "Car insurance policy.", "") with { Private = true, Sealed = [7, 8, 9], Always = false });

        var got = store.Get("web:alice", TestPlugin, "policy")!;
        got.Private.Should().BeTrue();
        got.Sealed.Should().Equal(7, 8, 9);
        got.Body.Should().BeEmpty();
        _index.Held[("web:alice", TestPlugin, "policy")].Body.Should().BeEmpty("the index never sees a private entry's text");
        _index.Checkpoints.Should().BeGreaterThan(0, "what the key held in clear leaves the log");
        RawRowCount("web:alice", "policy").Should().Be(2, "the log keeps that the key was written");
        Scalar("SELECT COUNT(*) FROM memory_entries WHERE payload LIKE '%Mapfre%'").Should().Be(0);

        // A private entry's body never reaches the store, whatever the record carried.
        store.Write("web:alice", Memory("pin", "Bank card PIN.", "4321") with { Private = true });
        store.Get("web:alice", TestPlugin, "pin")!.Body.Should().BeEmpty();
        _index.Held[("web:alice", TestPlugin, "pin")].Body.Should().BeEmpty();
    }

    [Fact]
    public void RewritingAKey_SupersedesRatherThanDuplicating()
    {
        var store = Create();
        store.Write("web:alice", Memory("game", "Prefers Factorio."));
        store.Write("web:alice", Memory("game", "Prefers Terraria now."));

        store.List("web:alice", TestPlugin).Should().ContainSingle()
            .Which.Summary.Should().Be("Prefers Terraria now.");
        store.Count("web:alice", TestPlugin).Should().Be(1);
    }

    [Fact]
    public void Forget_ErasesEveryTextTheKeyHeld_AndKeepsOnlyThatItWasForgotten()
    {
        var store = Create();
        store.Write("web:alice", Memory("game", "Prefers Factorio.", "Plays it on Fridays."));
        store.Write("web:alice", Memory("game", "Prefers Terraria now.", "Since the update."));

        store.Forget("web:alice", TestPlugin, "game").Should().BeTrue();
        store.Get("web:alice", TestPlugin, "game").Should().BeNull();
        store.List("web:alice", TestPlugin).Should().BeEmpty();
        store.Count("web:alice", TestPlugin).Should().Be(0);
        _index.Held.Should().NotContainKey(("web:alice", TestPlugin, "game"));

        // The rows stay, so the log still says the key was written and then forgotten; what they said is gone.
        RawRowCount("web:alice", "game").Should().Be(3);
        Scalar("SELECT COUNT(*) FROM memory_entries WHERE payload LIKE '%Factorio%' OR payload LIKE '%Terraria%'").Should().Be(0);
        _index.Checkpoints.Should().BeGreaterThan(0);
    }

    [Fact]
    public void Tidy_ErasesAsForgettingDoes_AndTellsNothingOfItToLeaveWhereItWasSaid()
    {
        var store = Create();
        store.Write("web:alice", Memory("home", "Lives in Girona.", "By the river."));
        store.Write("web:alice", Memory("game", "Prefers Factorio."));

        store.Tidy("web:alice", TestPlugin, "home").Should().BeTrue();
        store.Tidy("web:alice", TestPlugin, "home").Should().BeFalse("nothing stands there any more");
        store.Get("web:alice", TestPlugin, "home").Should().BeNull();
        store.Count("web:alice", TestPlugin).Should().Be(1);
        _index.Held.Should().NotContainKey(("web:alice", TestPlugin, "home"));
        Scalar("SELECT COUNT(*) FROM memory_entries WHERE payload LIKE '%Girona%' OR payload LIKE '%river%'").Should().Be(0);
        _index.Gone.Should().BeEmpty();

        store.Forget("web:alice", TestPlugin, "game").Should().BeTrue();
        _index.Gone.Should().Equal("game");
    }

    [Fact]
    public void Forget_UnknownKey_ReportsIt()
    {
        var store = Create();
        store.Forget("web:alice", TestPlugin, "never-written").Should().BeFalse();
    }

    [Fact]
    public void WritingAForgottenKeyAgain_RemembersIt()
    {
        var store = Create();
        store.Write("web:alice", Memory("game", "First."));
        store.Forget("web:alice", TestPlugin, "game");
        store.Write("web:alice", Memory("game", "Second.")).Should().BeTrue();

        store.Get("web:alice", TestPlugin, "game")!.Summary.Should().Be("Second.");
        store.Count("web:alice", TestPlugin).Should().Be(1);
    }

    [Fact]
    public void OwnersAreIsolated()
    {
        var store = Create();
        store.Write("web:alice", Memory("game", "Alice's."));
        store.Write("web:bob", Memory("game", "Bob's."));

        store.Get("web:alice", TestPlugin, "game")!.Summary.Should().Be("Alice's.");
        store.Get("web:bob", TestPlugin, "game")!.Summary.Should().Be("Bob's.");
        store.List("web:alice", TestPlugin).Should().ContainSingle();
    }

    [Fact]
    public void OwnersWhoseKeysSharePrefix_StayApart()
    {
        // The owner key is matched exactly, never by prefix — so web:alice cannot read web:alice2.
        var store = Create();
        store.Write("web:alice", Memory("game", "Alice's."));
        store.Write("web:alice2", Memory("game", "Alice2's."));

        store.List("web:alice", TestPlugin).Should().ContainSingle()
            .Which.Summary.Should().Be("Alice's.");
    }

    [Fact]
    public void RoomsOwnTheirMemories()
    {
        var store = Create();
        store.Write("room:g1-v42", Memory("channel-rules"));

        store.List("room:g1-v42", TestPlugin).Should().ContainSingle();
        store.List("web:alice", TestPlugin).Should().BeEmpty();
    }

    [Fact]
    public void NothingCapsHowManyEntriesOrHowLongOne()
    {
        var store = Create();
        var body = string.Join("\n", Enumerable.Range(1, 5_000).Select(i => $"Line {i} of a long shared document."));
        for (var i = 0; i < 300; i++)
            store.Write("web:alice", Memory($"k{i}", $"Entry {i}.")).Should().BeTrue();
        store.Write("web:alice", Memory("long", "A long document.", body)).Should().BeTrue();

        store.Count("web:alice", TestPlugin).Should().Be(301);
        store.Get("web:alice", TestPlugin, "long")!.Body.Should().Be(body);
    }

    [Fact]
    public void UntilAndAlways_RoundTrip_AndAnEntryWrittenWithNeitherIsReadEveryTurn()
    {
        var store = Create();
        store.Write("web:alice", Memory("plain"));
        store.Write("web:alice", Memory("shared") with { Until = new DateOnly(2026, 12, 12), Always = false });

        var plain = store.Get("web:alice", TestPlugin, "plain")!;
        plain.Until.Should().BeNull();
        plain.Always.Should().BeTrue();
        var shared = store.Get("web:alice", TestPlugin, "shared")!;
        shared.Until.Should().Be(new DateOnly(2026, 12, 12));
        shared.Always.Should().BeFalse();
        shared.ExpiredOn(new DateOnly(2026, 12, 12)).Should().BeFalse("the until day itself still holds");
        shared.ExpiredOn(new DateOnly(2026, 12, 13)).Should().BeTrue();
    }

    [Fact]
    public void EachWriteAndForget_ReachesTheIndex_AndAnIndexThatFails_LeavesTheEntryUnwritten()
    {
        var store = Create();
        store.Write("sub-1", Memory("pref", "Tests with Factorio.", plugin: "kgsm"));
        store.Write("sub-1", Memory("pref", "Tests with Terraria.", plugin: "kgsm"));
        _index.Held[("sub-1", "kgsm", "pref")].Summary.Should().Be("Tests with Terraria.", "the rewrite replaces what was indexed");

        _index.Fail = true;
        var refused = () => store.Write("sub-1", Memory("other", "Plays chess.", plugin: "kgsm"));
        refused.Should().Throw<InvalidOperationException>();
        _index.Fail = false;
        store.Get("sub-1", "kgsm", "other").Should().BeNull("the entry and its place in the index commit together");
        _index.Held.Should().NotContainKey(("sub-1", "kgsm", "other"));

        store.Forget("sub-1", "kgsm", "pref").Should().BeTrue();
        _index.Held.Should().BeEmpty();
    }

    [Fact]
    public void List_IsNewestWrittenFirst()
    {
        var store = Create();
        var older = new MemoryRecord("older", "Older.", "b", DateTimeOffset.UtcNow.AddDays(-2), null, TestPlugin);
        var newer = new MemoryRecord("newer", "Newer.", "b", DateTimeOffset.UtcNow, null, TestPlugin);
        store.Write("web:alice", older);
        store.Write("web:alice", newer);

        store.List("web:alice", TestPlugin).Select(m => m.Key).Should().Equal("newer", "older");
    }

    [Fact]
    public void SurvivesARestart()
    {
        var first = Create();
        first.Write("web:alice", Memory("game", "Prefers Factorio."));
        first.Forget("web:alice", TestPlugin, "game");
        first.Write("web:alice", Memory("other", "Something else."));

        // A second instance over the same file resolves to exactly the same standing memories.
        var second = Create();
        second.List("web:alice", TestPlugin).Should().ContainSingle()
            .Which.Key.Should().Be("other");
        second.Get("web:alice", TestPlugin, "game").Should().BeNull();
    }

    [Fact]
    public void BlankOwnerOrKey_WritesNothing()
    {
        // A turn that could not resolve an owner must never fall back to a shared namespace.
        var store = Create();
        store.Write("", Memory("game")).Should().BeFalse();
        store.Write("web:alice", Memory("")).Should().BeFalse();
        store.Forget("", TestPlugin, "game").Should().BeFalse();
        store.List("", TestPlugin).Should().BeEmpty();
        store.Get("", TestPlugin, "game").Should().BeNull();
    }

    /// <summary>A person's memory is one set for each agent: an agent reads only the lines it wrote.</summary>
    [Fact]
    public void AnAgentReadsOnlyItsOwnLines()
    {
        var store = Create();
        store.Write("sub-1", Memory("kgsm-pref", "Tests with Factorio.", plugin: "kgsm"));
        store.Write("sub-1", Memory("movie-pref", "Likes subtitles on.", plugin: "moviebot"));

        store.List("sub-1", "kgsm").Should().ContainSingle().Which.Key.Should().Be("kgsm-pref");
        store.List("sub-1", "moviebot").Should().ContainSingle().Which.Plugin.Should().Be("moviebot");
        store.Get("sub-1", "kgsm", "movie-pref").Should().BeNull("the line is another agent's, and its key says nothing of it");
        store.Count("sub-1", "kgsm").Should().Be(1);
    }

    [Fact]
    public void TwoAgentsHoldTheSameKeyApart()
    {
        var store = Create();
        store.Write("sub-1", Memory("language", "Prefers English.", plugin: "kgsm"));
        store.Write("sub-1", Memory("language", "Prefers Spanish.", plugin: "moviebot"));

        store.Get("sub-1", "kgsm", "language")!.Summary.Should().Be("Prefers English.");
        store.Get("sub-1", "moviebot", "language")!.Summary.Should().Be("Prefers Spanish.");

        store.Forget("sub-1", "kgsm", "language").Should().BeTrue();
        store.Get("sub-1", "moviebot", "language")!.Summary.Should().Be("Prefers Spanish.", "forgetting is the agent's own");
    }

    [Fact]
    public void AMemoryWithNoPlugin_IsRefused()
    {
        var store = Create();
        var act = () => store.Write("sub-1", Memory("a", plugin: ""));
        act.Should().Throw<ArgumentException>();
    }

    // ---- a file written before memory was per agent --------------------------------------------

    // The earlier shape: one standing line per person and key whichever agent wrote it, and a forgetting that names no agent.
    private void WriteEarlierFile(params (string Person, string Plugin, string Key, string Kind, string At, string Payload)[] rows) =>
        WriteFileOfVersion(2, rows);

    private void WriteFileOfVersion(int version, params (string Person, string Plugin, string Key, string Kind, string At, string Payload)[] rows)
    {
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_dbPath}");
        connection.Open();
        using var create = connection.CreateCommand();
        create.CommandText =
            $"""
            PRAGMA user_version = {version};
            CREATE TABLE memory_entries (
                id INTEGER PRIMARY KEY AUTOINCREMENT, person TEXT NOT NULL, plugin TEXT NOT NULL, memory_key TEXT NOT NULL,
                kind TEXT NOT NULL, created_at TEXT NOT NULL, payload TEXT NOT NULL);
            CREATE INDEX ix_memory_person ON memory_entries (person, memory_key, id);
            """;
        create.ExecuteNonQuery();
        foreach (var row in rows)
        {
            using var insert = connection.CreateCommand();
            insert.CommandText =
                "INSERT INTO memory_entries (person, plugin, memory_key, kind, created_at, payload) VALUES ($p, $g, $k, $kind, $at, $payload);";
            insert.Parameters.AddWithValue("$p", row.Person);
            insert.Parameters.AddWithValue("$g", row.Plugin);
            insert.Parameters.AddWithValue("$k", row.Key);
            insert.Parameters.AddWithValue("$kind", row.Kind);
            insert.Parameters.AddWithValue("$at", row.At);
            insert.Parameters.AddWithValue("$payload", row.Payload);
            insert.ExecuteNonQuery();
        }
    }

    private static string Payload(string summary) => $"{{\"summary\":\"{summary}\",\"body\":\"\",\"origin\":null}}";

    private int Scalar(string sql)
    {
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_dbPath}");
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    [Fact]
    public void AFileOfTheEarlierShape_KeepsEveryRowAndEveryLineThatStood()
    {
        WriteEarlierFile(
            ("sub-1", "kgsm", "diet", "write", "2026-01-01T10:00:00.0000000+00:00", Payload("Eats fish.")),
            ("sub-1", "kgsm", "game", "write", "2026-01-02T10:00:00.0000000+00:00", Payload("Plays Factorio.")),
            ("sub-1", "moviebot", "film", "write", "2026-01-03T10:00:00.0000000+00:00", Payload("Likes noir.")),
            ("sub-1", "kgsm", "old", "write", "2026-01-04T10:00:00.0000000+00:00", Payload("Will be forgotten.")),
            ("sub-1", "", "old", "forgotten", "2026-01-05T10:00:00.0000000+00:00", ""),
            ("sub-2", "moviebot", "film", "write", "2026-01-06T10:00:00.0000000+00:00", Payload("Likes comedies.")));
        var before = Scalar("SELECT COUNT(*) FROM memory_entries");

        var store = Create();

        Scalar("SELECT COUNT(*) FROM memory_entries").Should().BeGreaterThanOrEqualTo(before, "no row is dropped");
        Scalar("SELECT COUNT(*) FROM memory_entries WHERE kind = 'write'").Should().Be(5, "every write is still in the log");
        Scalar("PRAGMA user_version").Should().Be(StoreSchemaVersion);
        store.List("sub-1", "kgsm").Select(m => m.Key).Should().BeEquivalentTo("diet", "game");
        store.List("sub-1", "moviebot").Select(m => m.Key).Should().Equal("film");
        store.List("sub-2", "moviebot").Should().ContainSingle().Which.Summary.Should().Be("Likes comedies.");
        store.Get("sub-1", "kgsm", "old").Should().BeNull("a line forgotten before stays forgotten");
        store.Count("sub-1", "kgsm").Should().Be(2);
    }

    [Fact]
    public void AFileWrittenBeforeMemoryWasSearched_ReadsWhatStands_AndEveryLineAsAlways()
    {
        WriteFileOfVersion(3,
            ("sub-1", "kgsm", "diet", "write", "2026-01-01T10:00:00.0000000+00:00", Payload("Eats fish.")),
            ("sub-1", "kgsm", "game", "write", "2026-01-02T10:00:00.0000000+00:00", Payload("Plays Factorio.")),
            ("sub-1", "kgsm", "game", "forgotten", "2026-01-03T10:00:00.0000000+00:00", ""));

        var store = Create();

        Scalar("PRAGMA user_version").Should().Be(StoreSchemaVersion);
        store.List("sub-1", "kgsm").Should().ContainSingle().Which.Always.Should().BeTrue();
        store.List("sub-1", "kgsm").Single().Summary.Should().Be("Eats fish.");
    }

    [Fact]
    public void AFileOfTheEarlierShape_DoesNotBringBackALineAnotherAgentSupersededOrForgot()
    {
        // Under the earlier shape the latest write of a key stood whichever agent wrote it: moviebot's rewrite of
        // "language" replaced kgsm's, so only moviebot's line stood, and it was then forgotten.
        WriteEarlierFile(
            ("sub-1", "kgsm", "language", "write", "2026-01-01T10:00:00.0000000+00:00", Payload("Prefers English.")),
            ("sub-1", "moviebot", "language", "write", "2026-01-02T10:00:00.0000000+00:00", Payload("Prefers Spanish.")),
            ("sub-1", "kgsm", "colour", "write", "2026-01-01T11:00:00.0000000+00:00", Payload("Likes red.")),
            ("sub-1", "moviebot", "colour", "write", "2026-01-02T11:00:00.0000000+00:00", Payload("Likes blue.")),
            ("sub-1", "", "colour", "forgotten", "2026-01-03T11:00:00.0000000+00:00", ""));

        var store = Create();

        store.List("sub-1", "kgsm").Should().BeEmpty("kgsm's line of each key had been replaced before");
        store.List("sub-1", "moviebot").Should().ContainSingle().Which.Key.Should().Be("language");
        store.Get("sub-1", "moviebot", "colour").Should().BeNull();
    }

    [Fact]
    public void TheMigrationRunsOnce_AndTheStoreWritesAfterIt()
    {
        WriteEarlierFile(("sub-1", "kgsm", "diet", "write", "2026-01-01T10:00:00.0000000+00:00", Payload("Eats fish.")));
        Create();
        var rows = Scalar("SELECT COUNT(*) FROM memory_entries");

        var again = Create();

        Scalar("SELECT COUNT(*) FROM memory_entries").Should().Be(rows, "a file already moved is not moved again");
        again.Write("sub-1", Memory("game", "Plays Factorio.", plugin: "kgsm")).Should().BeTrue();
        again.List("sub-1", "kgsm").Should().HaveCount(2);
    }

    private const int StoreSchemaVersion = 4;

    /// <summary>Rows in the raw append-only table for one key — how a test sees that nothing was
    /// removed, since every read path resolves the log rather than exposing it.</summary>
    private int RawRowCount(string person, string memoryKey)
    {
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_dbPath}");
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            "SELECT COUNT(*) FROM memory_entries WHERE person = $person AND memory_key = $key;";
        cmd.Parameters.AddWithValue("$person", person);
        cmd.Parameters.AddWithValue("$key", memoryKey);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }
}
