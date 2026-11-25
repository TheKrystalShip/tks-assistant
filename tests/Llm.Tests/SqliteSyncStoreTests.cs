using System.Text.Json;

using FluentAssertions;

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Tests;

/// <summary>
/// Two databases, each with the stores a harness has, exchanging entries through <see cref="SqliteSyncStore"/>:
/// what one holds after a cursor is written to the other under its own person, and the other reads it as its own.
/// </summary>
public sealed class SqliteSyncStoreTests : IDisposable
{
    private const string Plugin = "pocket";
    private static readonly DateTimeOffset T0 = new(2026, 11, 25, 10, 0, 0, TimeSpan.Zero);

    private readonly List<string> _paths = [];

    /// <summary>One harness's stores over a database of its own, with the person it files everything under.</summary>
    private sealed class Side
    {
        public required string Name { get; init; }
        public required string Person { get; init; }
        public required string Scope { get; init; }
        public required SqliteConversationStore Conversations { get; init; }
        public required SqliteMemoryStore Memory { get; init; }
        public required SqlitePersonStore Profile { get; init; }
        public required SqliteApprovalStore Approvals { get; init; }
        public required SqliteSyncStore Sync { get; init; }
        public required string Path { get; init; }

        public string Key(string conversation) => Scope + ":" + conversation;
    }

    private Side NewSide(string name, string person)
    {
        var path = Path.Combine(Path.GetTempPath(), $"sync-{name}-{Guid.NewGuid():N}.db");
        _paths.Add(path);
        var options = Options.Create(new ConversationOptions { DatabasePath = path });
        var conversations = new SqliteConversationStore(options);
        return new Side
        {
            Name = name,
            Person = person,
            Scope = Uri.EscapeDataString(person),
            Conversations = conversations,
            Memory = new SqliteMemoryStore(options, Options.Create(new MemoryOptions())),
            Profile = new SqlitePersonStore(options, Options.Create(new PersonOptions())),
            Approvals = new SqliteApprovalStore(options),
            Sync = new SqliteSyncStore(options, conversations),
            Path = path,
        };
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var path in _paths)
            foreach (var suffix in new[] { "", "-wal", "-shm" })
                try { File.Delete(path + suffix); } catch { /* best-effort temp cleanup */ }
    }

    private static ConversationTurnRecord Turn(
        string key, string prompt, string final, DateTimeOffset at, IReadOnlyList<TurnAttachment>? attachments = null, string? turnKey = null) =>
        new()
        {
            ConversationId = key,
            StartedAt = at,
            CompletedAt = at,
            UserPrompt = prompt,
            Attachments = attachments,
            SystemPromptHash = "h",
            Tools = [],
            Iterations = 1,
            Outcome = TurnOutcome.Ok,
            Think = false,
            Final = final,
            TurnKey = turnKey,
        };

    // Everything a side holds after the start, read in pages of two and written to the other, as a driver would.
    private static async Task<(int Added, int Held, int Missing)> CopyConversationsAsync(Side from, Side to, long after = 0)
    {
        int added = 0, held = 0, missing = 0;
        bool more;
        do
        {
            var page = await from.Sync.ReadConversationsAsync(Plugin, from.Scope, after, 2);
            var written = await to.Sync.WriteConversationsAsync(Plugin, to.Scope, page.Entries, page.Attachments);
            (added, held, missing) = (added + written.Added, held + written.Held, missing + written.Missing.Count);
            written.Invalid.Should().BeEmpty();
            after = page.Next;
            more = page.More;
        }
        while (more);
        return (added, held, missing);
    }

    private static async Task<string> ModelContextAsync(Side side, string conversation) =>
        JsonSerializer.Serialize(await side.Conversations.GetModelContextAsync(Plugin, side.Key(conversation)));

    [Fact]
    public async Task A_conversation_with_steps_a_checkpoint_a_verdict_and_a_hide_reads_the_same_on_the_other_side()
    {
        var server = NewSide("server", "usr_alice");
        var phone = NewSide("phone", "local:phone-person");
        var key = server.Key("c1");

        await server.Conversations.PlaceAsync(Plugin, key, "server");
        await server.Conversations.AppendTurnAsync(Plugin, Turn(key, "first question", "first answer", T0));
        await server.Conversations.AppendTurnStartAsync(Plugin, Turn(key, "second question", "", T0.AddMinutes(1), turnKey: "u_2"));
        await server.Conversations.AppendTurnStepAsync(Plugin, new TurnStep("u_2", key, T0.AddMinutes(1), [], null));
        var second = await server.Conversations.AppendTurnAsync(Plugin, Turn(key, "second question", "second answer", T0.AddMinutes(2), turnKey: "u_2"));
        await server.Conversations.AppendTurnAsync(Plugin, Turn(key, "third question", "third answer", T0.AddMinutes(3)));
        await server.Conversations.AddCheckpointAsync(Plugin, key, "summary of the first two", second);
        await server.Conversations.SetTurnFeedbackAsync(Plugin, key, second, TurnFeedbackRating.Up, "good");
        await server.Conversations.SoftDeleteAsync(Plugin, key);

        var (added, held, missing) = await CopyConversationsAsync(server, phone);

        added.Should().BeGreaterThan(6);
        (held, missing).Should().Be((0, 0));
        (await ModelContextAsync(phone, "c1")).Should().Be(await ModelContextAsync(server, "c1"));
        (await phone.Conversations.GetHomeAsync(Plugin, phone.Key("c1"))).Should().Be("server");

        var original = await server.Conversations.GetHistoryAsync(Plugin, key);
        var copy = await phone.Conversations.GetHistoryAsync(Plugin, phone.Key("c1"));
        copy.Select(e => (e.Kind, e.Turn?.UserPrompt, e.CheckpointSummary)).Should().Equal(original.Select(e => (e.Kind, e.Turn?.UserPrompt, e.CheckpointSummary)));
        copy.Where(e => e.Turn is not null).Select(e => e.Turn!.ConversationId).Should().OnlyContain(id => id == phone.Key("c1"),
            "a turn's record names the conversation under the person of the side that holds it");
        copy.Single(e => e.Feedback is not null).Feedback!.Rating.Should().Be(TurnFeedbackRating.Up);
        (await phone.Conversations.ListConversationsAsync(Plugin, phone.Scope)).Should().BeEmpty("the hide synced");
        (await phone.Conversations.ListConversationsAsync(Plugin, phone.Scope, includeDeleted: true)).Should().ContainSingle();
    }

    [Fact]
    public async Task The_replay_point_of_a_checkpoint_names_the_same_turn_on_both_sides_whatever_the_row_ids()
    {
        var server = NewSide("server", "usr_alice");
        var phone = NewSide("phone", "local:phone-person");
        // The phone holds rows of its own first, so no row id of the server's is the same row on the phone.
        await phone.Conversations.AppendTurnAsync(Plugin, Turn(phone.Key("other"), "x", "y", T0));
        await phone.Conversations.AppendTurnAsync(Plugin, Turn(phone.Key("other"), "x2", "y2", T0));

        var key = server.Key("c1");
        await server.Conversations.AppendTurnAsync(Plugin, Turn(key, "q1", "a1", T0));
        var kept = await server.Conversations.AppendTurnAsync(Plugin, Turn(key, "q2", "a2", T0.AddMinutes(1)));
        await server.Conversations.AppendTurnAsync(Plugin, Turn(key, "q3", "a3", T0.AddMinutes(2)));
        await server.Conversations.AddCheckpointAsync(Plugin, key, "folded", kept);

        await CopyConversationsAsync(server, phone);

        (await ModelContextAsync(phone, "c1")).Should().Be(await ModelContextAsync(server, "c1"));
        var replay = await phone.Conversations.GetReplayAsync(Plugin, phone.Key("c1"));
        replay.Summary.Should().Be("folded");
        replay.Turns.Select(t => t.Turn!.UserPrompt).Should().Equal("q2", "q3");
    }

    [Fact]
    public async Task A_branch_and_a_verdict_on_a_branched_turn_keep_their_references_through_the_sync()
    {
        var server = NewSide("server", "usr_alice");
        var phone = NewSide("phone", "local:phone-person");
        var key = server.Key("c1");
        await server.Conversations.AppendTurnAsync(Plugin, Turn(key, "q1", "a1", T0));
        var cut = await server.Conversations.AppendTurnAsync(Plugin, Turn(key, "q2", "a2", T0.AddMinutes(1)));
        await server.Conversations.AppendTurnAsync(Plugin, Turn(key, "q3", "a3", T0.AddMinutes(2)));
        (await server.Conversations.CreateBranchAsync(Plugin, key, server.Key("b1"), cut)).Should().Be(BranchOutcome.Created);
        await server.Conversations.AppendTurnAsync(Plugin, Turn(server.Key("b1"), "q4", "a4", T0.AddMinutes(3)));
        await server.Conversations.SetTurnFeedbackAsync(Plugin, server.Key("b1"), cut, TurnFeedbackRating.Down, null);

        await CopyConversationsAsync(server, phone);

        (await ModelContextAsync(phone, "b1")).Should().Be(await ModelContextAsync(server, "b1"));
        var origin = await phone.Conversations.GetBranchSourceAsync(Plugin, phone.Key("b1"));
        origin!.ParentConversationId.Should().Be(phone.Key("c1"));
        var history = await phone.Conversations.GetHistoryAsync(Plugin, phone.Key("b1"));
        history.Select(e => e.Turn?.UserPrompt).Should().Equal("q1", "q2", "q4");
        history.Single(e => e.Feedback is not null).Feedback!.Rating.Should().Be(TurnFeedbackRating.Down);
    }

    [Fact]
    public async Task An_attachment_a_turn_names_travels_with_its_bytes_and_is_claimed_under_the_receivers_person()
    {
        var server = NewSide("server", "usr_alice");
        var phone = NewSide("phone", "local:phone-person");
        var key = server.Key("c1");
        var attachment = new TurnAttachment { Id = "a_1", Kind = TurnAttachment.Image, Name = "cat.png", MimeType = "image/png", Size = 4 };
        await server.Conversations.SaveAsync(Plugin, server.Scope, attachment, [1, 2, 3, 4]);
        await server.Conversations.ClaimAsync(Plugin, server.Scope, key, ["a_1"], []);
        await server.Conversations.SaveAsync(Plugin, server.Scope, attachment with { Id = "a_unclaimed" }, [9]);
        await server.Conversations.AppendTurnAsync(Plugin, Turn(key, "look", "a cat", T0, [attachment]));

        await CopyConversationsAsync(server, phone);

        var copy = await phone.Conversations.GetAsync(Plugin, "a_1");
        copy!.Owner.Should().Be(phone.Scope);
        copy.ConversationId.Should().Be(phone.Key("c1"));
        copy.Read().Should().Equal(1, 2, 3, 4);
        (await phone.Conversations.GetAsync(Plugin, "a_unclaimed")).Should().BeNull("only claimed attachments travel");
    }

    [Fact]
    public async Task Sending_what_the_other_side_holds_again_changes_nothing()
    {
        var server = NewSide("server", "usr_alice");
        var phone = NewSide("phone", "local:phone-person");
        var key = server.Key("c1");
        await server.Conversations.AppendTurnAsync(Plugin, Turn(key, "q", "a", T0));
        await server.Memory.WriteAsync(server.Person, new MemoryRecord("tea", "Likes tea", "", T0, null, "kgsm"));
        await server.Approvals.SaveAsync(Plugin, server.Person, "bash", "git *", "Run git", T0);

        await CopyConversationsAsync(server, phone);
        var memory = await server.Sync.ReadMemoryAsync(server.Person, 0, 100);
        var approvals = await server.Sync.ReadApprovalsAsync(Plugin, server.Person, 0, 100);
        await phone.Sync.WriteMemoryAsync(phone.Person, memory.Entries);
        await phone.Sync.WriteApprovalsAsync(Plugin, phone.Person, approvals.Entries);
        var rows = Rows(phone);

        var again = await CopyConversationsAsync(server, phone);
        var memoryAgain = await phone.Sync.WriteMemoryAsync(phone.Person, memory.Entries);
        var approvalsAgain = await phone.Sync.WriteApprovalsAsync(Plugin, phone.Person, approvals.Entries);

        again.Added.Should().Be(0);
        again.Held.Should().BeGreaterThan(0);
        (memoryAgain.Added, memoryAgain.Held).Should().Be((0, 1));
        (approvalsAgain.Added, approvalsAgain.Held).Should().Be((0, 1));
        Rows(phone).Should().Be(rows);
    }

    private static long Rows(Side side)
    {
        using var connection = new SqliteConnection($"Data Source={side.Path}");
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            "SELECT (SELECT COUNT(*) FROM conversation_entries) + (SELECT COUNT(*) FROM memory_entries) "
            + "+ (SELECT COUNT(*) FROM approval_entries) + (SELECT COUNT(*) FROM person_entries) + (SELECT COUNT(*) FROM attachments);";
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    [Fact]
    public async Task An_entry_whose_reference_is_not_held_is_not_written_and_is_named()
    {
        var server = NewSide("server", "usr_alice");
        var phone = NewSide("phone", "local:phone-person");
        var key = server.Key("c1");
        await server.Conversations.AppendTurnAsync(Plugin, Turn(key, "q1", "a1", T0));
        var turn = await server.Conversations.AppendTurnAsync(Plugin, Turn(key, "q2", "a2", T0.AddMinutes(1)));
        await server.Conversations.AddCheckpointAsync(Plugin, key, "folded", turn);
        var all = await server.Sync.ReadConversationsAsync(Plugin, server.Scope, 0, 100);
        var checkpoint = all.Entries.Single(e => e.Kind == "checkpoint");

        // The checkpoint alone: the turn it replays from was not sent.
        var written = await phone.Sync.WriteConversationsAsync(Plugin, phone.Scope, [checkpoint], []);

        written.Added.Should().Be(0);
        written.Missing.Should().Equal(checkpoint.Hash);
        Rows(phone).Should().Be(0);

        // Sent after what it names, it is written.
        (await phone.Sync.WriteConversationsAsync(Plugin, phone.Scope, all.Entries, [])).Added.Should().Be(all.Entries.Count);
    }

    [Fact]
    public async Task An_entry_whose_columns_do_not_hash_to_its_name_is_refused()
    {
        var server = NewSide("server", "usr_alice");
        var phone = NewSide("phone", "local:phone-person");
        await server.Memory.WriteAsync(server.Person, new MemoryRecord("tea", "Likes tea", "", T0, null, "kgsm"));
        var entry = (await server.Sync.ReadMemoryAsync(server.Person, 0, 10)).Entries.Single();

        var written = await phone.Sync.WriteMemoryAsync(phone.Person, [entry with { Payload = entry.Payload + " " }]);

        written.Added.Should().Be(0);
        written.Invalid.Should().Equal(entry.Hash);
    }

    [Fact]
    public async Task A_conversation_with_no_home_is_stamped_with_the_reading_sides_before_it_is_read()
    {
        var server = NewSide("server", "usr_alice");
        var key = server.Key("old");
        await server.Conversations.AppendTurnAsync(Plugin, Turn(key, "q", "a", T0));
        (await server.Conversations.GetHomeAsync(Plugin, key)).Should().BeNull();

        await server.Sync.StampAsync(Plugin, server.Scope, "server");
        await server.Sync.StampAsync(Plugin, server.Scope, "elsewhere");

        (await server.Conversations.GetHomeAsync(Plugin, key)).Should().Be("server");
        (await server.Sync.ReadConversationsAsync(Plugin, server.Scope, 0, 100)).Entries
            .Count(e => e.Kind == "moved").Should().Be(1);
    }

    [Fact]
    public async Task A_read_answers_only_the_plugins_conversations_of_the_scope()
    {
        var server = NewSide("server", "usr_alice");
        await server.Conversations.AppendTurnAsync(Plugin, Turn(server.Key("mine"), "q", "a", T0));
        await server.Conversations.AppendTurnAsync("kgsm", Turn(server.Key("theirs"), "q", "a", T0));
        await server.Conversations.AppendTurnAsync(Plugin, Turn(Uri.EscapeDataString("usr_bob") + ":b", "q", "a", T0));
        await server.Conversations.AppendTurnAsync(Plugin, Turn("no-scope", "q", "a", T0));

        var page = await server.Sync.ReadConversationsAsync(Plugin, server.Scope, 0, 100);

        page.Entries.Select(e => e.Conversation).Should().OnlyContain(c => c == "mine");
        page.More.Should().BeFalse();
    }

    [Fact]
    public async Task A_page_ends_at_its_limit_and_the_cursor_continues_after_it()
    {
        var server = NewSide("server", "usr_alice");
        for (var i = 0; i < 5; i++)
            await server.Conversations.AppendTurnAsync(Plugin, Turn(server.Key("c"), $"q{i}", $"a{i}", T0.AddMinutes(i)));

        var first = await server.Sync.ReadConversationsAsync(Plugin, server.Scope, 0, 2);
        var second = await server.Sync.ReadConversationsAsync(Plugin, server.Scope, first.Next, 2);
        var third = await server.Sync.ReadConversationsAsync(Plugin, server.Scope, second.Next, 2);

        (first.Entries.Count, first.More).Should().Be((2, true));
        (second.Entries.Count, second.More).Should().Be((2, true));
        (third.Entries.Count, third.More).Should().Be((1, false));
        first.Entries.Concat(second.Entries).Concat(third.Entries).Select(e => e.Hash).Distinct().Should().HaveCount(5);
    }

    [Fact]
    public async Task Memory_and_profile_entries_of_every_plugin_travel_and_the_person_is_the_receivers()
    {
        var server = NewSide("server", "usr_alice");
        var phone = NewSide("phone", "local:phone-person");
        await server.Memory.WriteAsync(server.Person, new MemoryRecord("tea", "Likes tea", "black", T0, null, "kgsm"));
        await server.Memory.WriteAsync(server.Person, new MemoryRecord("cat", "Has a cat", "", T0.AddMinutes(1), null, "pocket"));
        await server.Memory.ForgetAsync(server.Person, "cat");
        await server.Memory.WriteAsync("usr_bob", new MemoryRecord("x", "Not hers", "", T0, null, "kgsm"));

        var page = await server.Sync.ReadMemoryAsync(server.Person, 0, 100);
        var written = await phone.Sync.WriteMemoryAsync(phone.Person, page.Entries);

        page.Entries.Select(e => e.Key).Should().Equal("tea", "cat", "cat");
        written.Added.Should().Be(3);
        var listed = await phone.Memory.ListAsync(phone.Person);
        listed.Select(m => (m.Key, m.Plugin)).Should().Equal(("tea", "kgsm"));
        (await phone.Memory.ListAsync("usr_bob")).Should().BeEmpty();
    }

    [Fact]
    public async Task A_profile_read_and_write_carry_only_the_keys_the_caller_admits()
    {
        var server = NewSide("server", "usr_alice");
        var phone = NewSide("phone", "local:phone-person");
        foreach (var key in new[] { "name", "diet", "pocket.mood", "other.mood" })
            await server.Profile.WriteFactAsync(server.Person, new PersonFactRecord(key, "v-" + key, null, T0, null, "pocket"));

        bool Admit(string key) => key is "name" or "pocket.mood";
        var page = await server.Sync.ReadProfileAsync(server.Person, Admit, 0, 100);
        page.Entries.Select(e => e.Key).Should().Equal("name", "pocket.mood");

        var everything = await server.Sync.ReadProfileAsync(server.Person, _ => true, 0, 100);
        var written = await phone.Sync.WriteProfileAsync(phone.Person, Admit, everything.Entries);

        (written.Added, written.Rejected).Should().Be((2, 2));
        (await phone.Profile.ListFactsAsync(phone.Person)).Select(f => f.Key).Should().BeEquivalentTo("name", "pocket.mood");
    }

    [Fact]
    public async Task A_grant_on_one_side_and_a_later_removal_on_the_other_leave_it_removed_on_both()
    {
        var server = NewSide("server", "usr_alice");
        var phone = NewSide("phone", "local:phone-person");
        var granted = await server.Approvals.SaveAsync(Plugin, server.Person, "bash", "git *", "Run git", T0);
        await Exchange(server, phone);
        (await phone.Approvals.ListAsync(Plugin, phone.Person)).Should().ContainSingle().Which.Id.Should().Be(granted.Id);

        await phone.Approvals.RemoveAsync(Plugin, phone.Person, granted.Id);
        await Exchange(phone, server);

        (await server.Approvals.ListAsync(Plugin, server.Person)).Should().BeEmpty();
        (await phone.Approvals.ListAsync(Plugin, phone.Person)).Should().BeEmpty();
    }

    private static async Task Exchange(Side from, Side to)
    {
        var approvals = await from.Sync.ReadApprovalsAsync(Plugin, from.Person, 0, 100);
        await to.Sync.WriteApprovalsAsync(Plugin, to.Person, approvals.Entries);
        var memory = await from.Sync.ReadMemoryAsync(from.Person, 0, 100);
        await to.Sync.WriteMemoryAsync(to.Person, memory.Entries);
        var profile = await from.Sync.ReadProfileAsync(from.Person, _ => true, 0, 100);
        await to.Sync.WriteProfileAsync(to.Person, _ => true, profile.Entries);
    }

    [Fact]
    public async Task An_older_entry_that_arrives_later_with_a_higher_row_id_does_not_stand()
    {
        var server = NewSide("server", "usr_alice");
        var phone = NewSide("phone", "local:phone-person");
        await server.Memory.WriteAsync(server.Person, new MemoryRecord("tea", "old: likes tea", "", T0, null, "kgsm"));
        await server.Profile.WriteFactAsync(server.Person, new PersonFactRecord("name", "Old", null, T0, null, "kgsm"));
        await server.Approvals.SaveAsync(Plugin, server.Person, "bash", "git *", "Run git", T0);

        await phone.Memory.WriteAsync(phone.Person, new MemoryRecord("tea", "new: likes coffee", "", T0.AddHours(1), null, "kgsm"));
        await phone.Profile.WriteFactAsync(phone.Person, new PersonFactRecord("name", "New", null, T0.AddHours(1), null, "kgsm"));
        var removed = await phone.Approvals.SaveAsync(Plugin, phone.Person, "bash", "git *", "Run git", T0.AddHours(1));
        await phone.Approvals.RemoveAsync(Plugin, phone.Person, removed.Id);

        await Exchange(server, phone);

        (await phone.Memory.GetAsync(phone.Person, "tea"))!.Summary.Should().Be("new: likes coffee");
        (await phone.Profile.ListFactsAsync(phone.Person)).Single().Value.Should().Be("New");
        (await phone.Approvals.ListAsync(Plugin, phone.Person)).Should().BeEmpty("the removal is newer than the grant that arrived after it");

        await Exchange(phone, server);

        (await server.Memory.GetAsync(server.Person, "tea"))!.Summary.Should().Be("new: likes coffee");
        (await server.Profile.ListFactsAsync(server.Person)).Single().Value.Should().Be("New");
        (await server.Approvals.ListAsync(Plugin, server.Person)).Should().BeEmpty();
    }

    [Fact]
    public async Task Two_entries_written_at_the_same_instant_stand_the_same_on_both_sides_by_the_greater_hash()
    {
        var server = NewSide("server", "usr_alice");
        var phone = NewSide("phone", "local:phone-person");
        await server.Memory.WriteAsync(server.Person, new MemoryRecord("tea", "from the server", "", T0, null, "kgsm"));
        await phone.Memory.WriteAsync(phone.Person, new MemoryRecord("tea", "from the phone", "", T0, null, "kgsm"));
        await server.Approvals.SaveAsync(Plugin, server.Person, "bash", "git *", "Run git", T0);
        await phone.Approvals.SaveAsync(Plugin, phone.Person, "bash", "git *", "Run git", T0);

        var fromServer = (await server.Sync.ReadMemoryAsync(server.Person, 0, 10)).Entries.Single();
        var fromPhone = (await phone.Sync.ReadMemoryAsync(phone.Person, 0, 10)).Entries.Single();
        var winner = string.CompareOrdinal(fromServer.Hash, fromPhone.Hash) > 0 ? "from the server" : "from the phone";

        await Exchange(server, phone);
        await Exchange(phone, server);

        (await server.Memory.GetAsync(server.Person, "tea"))!.Summary.Should().Be(winner);
        (await phone.Memory.GetAsync(phone.Person, "tea"))!.Summary.Should().Be(winner);
        (await server.Approvals.ListAsync(Plugin, server.Person)).Should().ContainSingle();
        (await phone.Approvals.ListAsync(Plugin, phone.Person)).Should().ContainSingle();
    }

    [Fact]
    public async Task Entries_written_before_hashes_were_kept_are_hashed_when_read_and_when_written_over()
    {
        var server = NewSide("server", "usr_alice");
        var phone = NewSide("phone", "local:phone-person");
        await server.Memory.WriteAsync(server.Person, new MemoryRecord("tea", "Likes tea", "", T0, null, "kgsm"));
        await server.Conversations.AppendTurnAsync(Plugin, Turn(server.Key("c"), "q", "a", T0));
        using (var connection = new SqliteConnection($"Data Source={server.Path}"))
        {
            connection.Open();
            using var drop = connection.CreateCommand();
            drop.CommandText = "DELETE FROM sync_hashes;";
            drop.ExecuteNonQuery();
        }

        var memory = await server.Sync.ReadMemoryAsync(server.Person, 0, 10);
        var conversation = await server.Sync.ReadConversationsAsync(Plugin, server.Scope, 0, 10);
        // The phone holds the same entries but kept no hashes; a write of them finds them held.
        await phone.Sync.WriteMemoryAsync(phone.Person, memory.Entries);
        await phone.Sync.WriteConversationsAsync(Plugin, phone.Scope, conversation.Entries, []);
        using (var connection = new SqliteConnection($"Data Source={phone.Path}"))
        {
            connection.Open();
            using var drop = connection.CreateCommand();
            drop.CommandText = "DELETE FROM sync_hashes;";
            drop.ExecuteNonQuery();
        }

        var again = await phone.Sync.WriteMemoryAsync(phone.Person, memory.Entries);
        var againConversation = await phone.Sync.WriteConversationsAsync(Plugin, phone.Scope, conversation.Entries, []);

        (again.Added, again.Held).Should().Be((0, 1));
        (againConversation.Added, againConversation.Held).Should().Be((0, conversation.Entries.Count));
    }
}
