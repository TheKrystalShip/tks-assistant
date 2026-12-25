using System.Net;
using System.Net.Http.Json;

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Assistant;
using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Harness.Past;
using TheKrystalShip.Harness.Person;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

using Json = TheKrystalShip.Agent.Contracts.AgentContractsJsonContext;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// What the search of a person's past conversations holds, read from the index's own tables: what enters, and that each act which takes
/// something back takes it out in the act itself, for good.
/// </summary>
public class PastIndexTests
{
    private const string Una = "user-1", Bo = "user-2";

    // Words that stand in one turn each, so what the index holds of a turn is seen by its word.
    private const string Plumber = "quetzalplumber", Kitchen = "narwhalkitchen", Secret = "axolotlsecret";

    private static HarnessFixture Harness(params (string Key, string? Value)[] settings) => new(settings.ToDictionary(s => s.Key, s => s.Value));

    private static async Task<List<Frame>> SayAsync(
        HarnessFixture fx, string hash, string message, string prompt, string conversation = "c1", string agent = "kgsm", string subject = Una,
        Action<TurnRequest>? shape = null, params ModelStep[] steps)
    {
        if (steps.Length > 0)
            fx.Scheduler.Enqueue(steps);
        await using var stream = await fx.OpenTurnAsync(hash, message, prompt, conversation, agent, r =>
        {
            r.Person = new TurnPerson { Subject = subject, DisplayName = "Una" };
            shape?.Invoke(r);
        });
        var frames = await stream.ReadToEndAsync();
        frames[^1].Type.Should().Be("turn.final");
        return frames;
    }

    private static ModelStep Remember(string text) => Steps.Call(("remember", $$"""{"text":"{{text}}"}"""));

    private static PastIndex IndexOf(HarnessFixture fx) => fx.Services.GetRequiredService<PastIndex>();

    // Whether any table of the index holds the word, in a turn's title, its text or its searched words.
    private static bool Holds(HarnessFixture fx, string word)
    {
        Settle(fx);
        using var connection = new SqliteConnection($"Data Source={Path.Combine(fx.Root, "state.db")};Mode=ReadOnly");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT (SELECT COUNT(*) FROM emb_items WHERE kind = 'turn' AND instr(lower(title || ' ' || text), $word) > 0)
                 + (SELECT COUNT(*) FROM emb_turn_words WHERE emb_turn_words MATCH $word)
            """;
        command.Parameters.AddWithValue("$word", word);
        return Convert.ToInt32(command.ExecuteScalar()) > 0;
    }

    private static List<(string Owner, string Agent, string Conversation, string Title, string Text)> Items(HarnessFixture fx)
    {
        Settle(fx);
        using var connection = new SqliteConnection($"Data Source={Path.Combine(fx.Root, "state.db")};Mode=ReadOnly");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT owner_primary, owner_secondary, subject, title, text FROM emb_items WHERE kind = 'turn' ORDER BY CAST(item_key AS INTEGER)";
        var items = new List<(string, string, string, string, string)>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            items.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4)));
        return items;
    }

    private static async Task<ConversationHistory> HistoryAsync(HarnessFixture fx, string conversation = "c1") =>
        (await fx.Client().GetFromJsonAsync(HarnessRoutes.Conversation(Una, conversation), Json.Default.ConversationHistory))!;

    private static async Task<MemoryEntry> EntryAsync(HarnessFixture fx) =>
        (await fx.Client().GetFromJsonAsync(HarnessRoutes.Memories(Una), Json.Default.MemoryList))!.Memories.Should().ContainSingle().Subject;

    private static async Task ForgetAsync(HarnessFixture fx, string key) =>
        (await fx.Client().DeleteAsync(HarnessRoutes.Memory(Una, key))).StatusCode.Should().Be(HttpStatusCode.NoContent);

    // Reads everything that waits into the index, as the background run does.
    private static void ReadAll(HarnessFixture fx) =>
        fx.Services.GetRequiredService<PastRunner>().ReadAsync(null, null, int.MaxValue, null, CancellationToken.None).GetAwaiter().GetResult();

    // Waits until the words of every turn that left have left the index too.
    private static void Settle(HarnessFixture fx) => fx.Services.GetRequiredService<PastRunner>().SettledAsync().GetAwaiter().GetResult();

    // The switch off and on, and everything stored read again: what was kept out has to stay out.
    private static void Again(HarnessFixture fx)
    {
        IndexOf(fx).Set("kgsm", Una, false);
        Items(fx).Should().BeEmpty();
        IndexOf(fx).Set("kgsm", Una, true);
        ReadAll(fx);
    }

    // The database as a harness without the search left it: nothing says what was forgotten but the turns and the memory.
    private static void Unsearched(HarnessFixture fx)
    {
        IndexOf(fx).Set("kgsm", Una, false);
        Settle(fx);
        using var connection = IndexOf(fx).Open();
        using var clear = connection.CreateCommand();
        clear.CommandText = "DELETE FROM past_out; DELETE FROM past_read; DELETE FROM past_off;";
        clear.ExecuteNonQuery();
    }

    [Fact]
    public async Task A_turn_is_what_was_said_and_answered_under_its_conversations_title()
    {
        await using var fx = Harness();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        await SayAsync(fx, hash, "m1", $"the {Plumber} comes Friday", steps: Steps.Say("Noted, Friday."));
        await SayAsync(fx, hash, "m2", "and the paint?", steps: Steps.Say($"For the {Kitchen}, two litres."));

        Items(fx).Should().Equal(
            (Una, "kgsm", $"{Una}:c1", $"the {Plumber} comes Friday", $"the {Plumber} comes Friday\nNoted, Friday."),
            (Una, "kgsm", $"{Una}:c1", $"the {Plumber} comes Friday", $"and the paint?\nFor the {Kitchen}, two litres."));
        IndexOf(fx).StateOf("kgsm", Una).Should().Be(new PastConversations { On = true, Conversations = 1, Since = fx.Clock.GetUtcNow() });
    }

    [Fact]
    public async Task Each_person_and_each_agent_has_a_search_of_its_own()
    {
        await using var fx = Harness();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var other = await fx.RegisterAsync(Profiles.Kgsm() with { Id = "movies" });

        await SayAsync(fx, hash, "m1", Plumber);
        await SayAsync(fx, hash, "m2", Kitchen, subject: Bo);
        await SayAsync(fx, other, "m3", Secret, agent: "movies");

        Items(fx).Select(i => (i.Owner, i.Agent, i.Text)).Should().Equal(
            (Una, "kgsm", $"{Plumber}\nok"), (Bo, "kgsm", $"{Kitchen}\nok"), (Una, "movies", $"{Secret}\nok"));
        IndexOf(fx).Set("kgsm", Una, false);
        Items(fx).Select(i => (i.Owner, i.Agent)).Should().Equal((Bo, "kgsm"), (Una, "movies"));
    }

    [Fact]
    public async Task Results_of_tools_are_not_in_it()
    {
        await using var fx = Harness();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        (await fx.Client().PutAsJsonAsync(HarnessRoutes.Memory(Una, "boiler"), new MemoryWrite { Summary = $"The boiler is {Secret}" }, Json.Default.MemoryWrite))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        await SayAsync(fx, hash, "m1", "what boiler do I have", steps: [Steps.Call(("recall", """{"query":"boiler"}""")), Steps.Say("An old one.")]);

        Items(fx).Should().ContainSingle().Which.Text.Should().Be("what boiler do I have\nAn old one.");
        Holds(fx, Secret).Should().BeFalse();
    }

    [Fact]
    public async Task A_sub_agents_conversation_and_the_turn_its_report_starts_are_not_in_it()
    {
        await using var fx = Harness();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var harness = fx.Services.GetRequiredService<LocalHarness>();
        var started = await SayAsync(fx, hash, "m1", Kitchen,
            steps: [Steps.Call(("subagent", $$"""{"description":"Look","prompt":"look for {{Plumber}}"}""")), Steps.Say("Launched.")]);
        var child = started.Single(f => f.Type == FrameTypes.ToolSuccess).Data.GetProperty("card").GetProperty("id").GetString()!;
        var task = (await harness.WorkAsync("kgsm")).Queued.Single(q => q.ConversationId == child);

        await SayAsync(fx, hash, task.MessageId, "", child, shape: r => r.InputId = task.InputId, steps: Steps.Say($"Found the {Plumber}."));
        await SayAsync(fx, hash, "m2", $"and what of the {Secret}", child);
        await harness.TurnsIdleAsync();
        var report = (await harness.WorkAsync("kgsm")).Queued.Single(q => q.ConversationId == "c1");
        await SayAsync(fx, hash, report.MessageId, "", shape: r => r.InputId = report.InputId, steps: Steps.Say($"The {Plumber} was found."));

        Items(fx).Should().ContainSingle().Which.Text.Should().Be($"{Kitchen}\nLaunched.");
        Again(fx);
        Items(fx).Should().ContainSingle();
        IndexOf(fx).StateOf("kgsm", Una).Reading.Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_deleted_conversation_leaves_it_and_not_another(bool erases)
    {
        await using var fx = Harness(("Assistant:Agents:kgsm:EraseDeleted", erases ? "true" : "false"));
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await SayAsync(fx, hash, "m1", Plumber);
        await SayAsync(fx, hash, "m2", Kitchen, conversation: "c2");

        (await fx.Client().DeleteAsync(HarnessRoutes.Conversation(Una, "c1"))).StatusCode.Should().Be(HttpStatusCode.NoContent);

        Holds(fx, Plumber).Should().BeFalse();
        Items(fx).Should().ContainSingle().Which.Conversation.Should().Be($"{Una}:c2");
        IndexOf(fx).Waiting().Should().BeEmpty();
        Again(fx);
        Holds(fx, Plumber).Should().BeFalse();
        Holds(fx, Kitchen).Should().BeTrue();
    }

    [Fact]
    public async Task Everything_erased_of_a_person_leaves_it()
    {
        await using var fx = Harness(("Assistant:Agents:kgsm:EraseDeleted", "true"));
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await SayAsync(fx, hash, "m1", Plumber);
        await SayAsync(fx, hash, "m2", Kitchen, conversation: "c2", subject: Bo);

        (await fx.Client().DeleteAsync(HarnessRoutes.Holdings(Una))).EnsureSuccessStatusCode();

        Items(fx).Should().ContainSingle().Which.Owner.Should().Be(Bo);
        IndexOf(fx).StateOf("kgsm", Una).Should().Be(new PastConversations { On = true });
    }

    [Fact]
    public async Task A_person_erased_under_an_agent_that_is_configured_no_more_leaves_it_there_too()
    {
        await using var fx = Harness();
        await SayAsync(fx, await fx.RegisterAsync(Profiles.Kgsm()), "m1", Plumber);
        // What an agent that has since left the configuration holds: the same rows under its name.
        using (var connection = IndexOf(fx).Open())
        {
            using var rename = connection.CreateCommand();
            rename.CommandText = "UPDATE conversation_entries SET plugin = 'retired'; UPDATE past_read SET plugin = 'retired'; UPDATE emb_items SET owner_secondary = 'retired';";
            rename.ExecuteNonQuery();
        }

        await SayAsync(fx, await fx.RegisterAsync(Profiles.Kgsm()), "m2", Kitchen);
        fx.Services.GetRequiredService<IOptions<AssistantOptions>>().Value.Agents.Should().NotContainKey("retired");

        var left = await fx.Services.GetRequiredService<LocalHarness>().EraseHoldingsAsync("retired", Una, CancellationToken.None);

        left.Value!.Conversations.Should().Be(0);
        Items(fx).Should().ContainSingle().Which.Text.Should().Be($"{Kitchen}\nok");
        Holds(fx, Plumber).Should().BeFalse();
    }

    [Fact]
    public async Task A_conversation_a_fork_still_reads_leaves_it_when_it_is_deleted_and_the_fork_adds_its_own_turns_alone()
    {
        await using var fx = Harness(("Assistant:Agents:kgsm:EraseDeleted", "true"));
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await SayAsync(fx, hash, "m1", Plumber);
        var through = (await HistoryAsync(fx)).Entries[^1].RecordId;
        (await fx.Client().PostAsJsonAsync(
            HarnessRoutes.Branches(Una, "c1"), new BranchConversationRequest { ConversationId = "b1", ThroughRecordId = through }, Json.Default.BranchConversationRequest))
            .EnsureSuccessStatusCode();
        await SayAsync(fx, hash, "m2", Kitchen, conversation: "b1");
        Items(fx).Select(i => i.Conversation).Should().Equal($"{Una}:c1", $"{Una}:b1");

        await fx.Client().DeleteAsync(HarnessRoutes.Conversation(Una, "c1"));

        Items(fx).Should().ContainSingle().Which.Text.Should().Be($"{Kitchen}\nok");
        Holds(fx, Plumber).Should().BeFalse();
        Again(fx);
        Holds(fx, Plumber).Should().BeFalse("the fork reads the turns, and they are not its own");
    }

    [Fact]
    public async Task What_a_rewind_takes_back_leaves_it()
    {
        await using var fx = Harness();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await SayAsync(fx, hash, "m1", Plumber);
        var kept = (await HistoryAsync(fx)).Entries[^1].RecordId;
        await SayAsync(fx, hash, "m2", $"about {Secret}");
        await SayAsync(fx, hash, "m3", $"more of {Secret}");

        await SayAsync(fx, hash, "m4", Kitchen, shape: r => r.RewindThrough = kept);

        Items(fx).Select(i => i.Text).Should().Equal($"{Plumber}\nok", $"{Kitchen}\nok");
        Holds(fx, Secret).Should().BeFalse();
        Again(fx);
        Holds(fx, Secret).Should().BeFalse();
        Items(fx).Should().HaveCount(2);
    }

    [Fact]
    public async Task A_rewind_past_the_first_message_leaves_no_title_that_says_it()
    {
        await using var fx = Harness();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await SayAsync(fx, hash, "m1", $"about {Secret}");

        await SayAsync(fx, hash, "m2", Kitchen, shape: r => r.RewindThrough = 0);

        Items(fx).Should().ContainSingle().Which.Title.Should().Be(Kitchen);
        Holds(fx, Secret).Should().BeFalse();
    }

    [Fact]
    public async Task Forgetting_an_entry_takes_out_the_turn_it_was_said_in_and_the_title_it_gave()
    {
        await using var fx = Harness();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await SayAsync(fx, hash, "m1", $"my code is {Secret}", steps: [Remember("Uses a code at work."), Steps.Say("Kept.")]);
        await SayAsync(fx, hash, "m2", Plumber);
        await SayAsync(fx, hash, "m3", Kitchen, conversation: "c2");
        Holds(fx, Secret).Should().BeTrue();

        await ForgetAsync(fx, (await EntryAsync(fx)).Key);

        Items(fx).Select(i => (i.Title, i.Text)).Should().Equal(("", $"{Plumber}\nok"), (Kitchen, $"{Kitchen}\nok"));
        Holds(fx, Secret).Should().BeFalse();
        Again(fx);
        Holds(fx, Secret).Should().BeFalse("what was kept out stays out");
        Items(fx).Should().HaveCount(2);
    }

    [Fact]
    public async Task Forgetting_takes_out_every_turn_that_read_the_entry_or_had_it_beside_its_message()
    {
        await using var fx = Harness();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        (await fx.Client().PutAsJsonAsync(
            HarnessRoutes.Memory(Una, "alarm"), new MemoryWrite { Summary = $"The alarm code is {Secret}", Always = false }, Json.Default.MemoryWrite)).EnsureSuccessStatusCode();
        await SayAsync(fx, hash, "m1", "what is it", conversation: "c1",
            steps: [Steps.Call(("recall", """{"query":"alarm"}""")), Steps.Say($"It is {Secret}.")]);
        var beside = await SayAsync(fx, hash, "m2", "the alarm code please", conversation: "c2", steps: Steps.Say($"{Secret}, again."));
        beside.Should().Contain(f => f.Type == FrameTypes.MemoryUsed);
        await SayAsync(fx, hash, "m3", Kitchen, conversation: "c3");
        Items(fx).Should().HaveCount(3);

        await ForgetAsync(fx, "alarm");

        Items(fx).Should().ContainSingle().Which.Conversation.Should().Be($"{Una}:c3");
        Again(fx);
        Holds(fx, Secret).Should().BeFalse();
    }

    [Fact]
    public async Task An_answer_the_person_kept_takes_its_turn_out_with_it()
    {
        await using var fx = Harness();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await SayAsync(fx, hash, "m1", Plumber);
        await SayAsync(fx, hash, "m2", "which code", steps: Steps.Say($"It is {Secret}."));
        var answer = (await HistoryAsync(fx)).Entries[^1].RecordId;
        (await fx.Client().PutAsJsonAsync(
            HarnessRoutes.Memory(Una, "kept"),
            new MemoryWrite { Summary = "The code.", From = new MemoryShare { Conversation = "c1", RecordId = answer, Kind = MemorySource.Answer } },
            Json.Default.MemoryWrite)).EnsureSuccessStatusCode();
        // Written over by hand since: every write of the entry counts, not the last alone.
        (await fx.Client().PutAsJsonAsync(HarnessRoutes.Memory(Una, "kept"), new MemoryWrite { Summary = "A code." }, Json.Default.MemoryWrite)).EnsureSuccessStatusCode();

        await ForgetAsync(fx, "kept");

        Items(fx).Should().ContainSingle().Which.Text.Should().Be($"{Plumber}\nok");
    }

    [Fact]
    public async Task An_entry_every_turn_reads_takes_out_the_turn_it_was_said_in_and_no_other()
    {
        await using var fx = Harness();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await SayAsync(fx, hash, "m1", $"I live at {Secret}", steps: [Remember($"Lives at {Secret}."), Steps.Say("Kept.")]);
        (await EntryAsync(fx)).Always.Should().BeTrue();
        await SayAsync(fx, hash, "m2", Plumber, conversation: "c2");

        await ForgetAsync(fx, (await EntryAsync(fx)).Key);

        Items(fx).Should().ContainSingle().Which.Text.Should().Be($"{Plumber}\nok");
    }

    [Fact]
    public async Task Making_an_entry_private_takes_out_what_forgetting_it_would()
    {
        await using var fx = Harness(("Harness:PrivateMemory", "true"));
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await SayAsync(fx, hash, "m1", $"my code is {Secret}", steps: [Remember("Has a code."), Steps.Say("Kept.")]);
        var key = (await EntryAsync(fx)).Key;
        await SayAsync(fx, hash, "m2", "which one", conversation: "c2",
            steps: [Steps.Call(("recall", $$"""{"query":"{{key}}"}""")), Steps.Say($"{Secret}.")]);
        await SayAsync(fx, hash, "m3", Kitchen, conversation: "c3");

        (await fx.Client().PutAsJsonAsync(
            HarnessRoutes.Memory(Una, key), new MemoryWrite { Summary = "A code.", Private = true, SealedBody = [1, 2, 3] }, Json.Default.MemoryWrite))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        Items(fx).Should().ContainSingle().Which.Conversation.Should().Be($"{Una}:c3");
        Again(fx);
        Holds(fx, Secret).Should().BeFalse();
    }

    [Fact]
    public async Task A_turn_that_opened_a_private_entry_never_enters()
    {
        await using var fx = Harness(("Harness:PrivateMemory", "true"));
        (await fx.Client().PutAsJsonAsync(
            HarnessRoutes.Memory(Una, "policy"), new MemoryWrite { Summary = "Car policy.", Private = true, SealedBody = [1] }, Json.Default.MemoryWrite)).EnsureSuccessStatusCode();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Call(("recall", """{"query":"policy"}""")), Steps.Say($"It is {Secret}."));
        await using (var stream = await fx.OpenTurnAsync(hash, prompt: "my policy number"))
        {
            var turnId = (await stream.NextAsync())!.Str("turnId")!;
            Frame? asked;
            while ((asked = await stream.NextAsync()) is not null && asked.Type != FrameTypes.MemoryOpen)
            {
            }

            fx.Services.GetRequiredService<LocalHarness>().OpenMemory("kgsm", turnId, asked!.Str("callId")!, new MemoryOpening { Body = Secret }).Should().BeNull();
            await stream.ReadToEndAsync();
        }

        Items(fx).Should().BeEmpty();
        Again(fx);
        Items(fx).Should().BeEmpty();
    }

    [Fact]
    public async Task A_turn_in_which_the_assistant_forgot_an_entry_never_enters()
    {
        await using var fx = Harness();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await SayAsync(fx, hash, "m1", "I use something", steps: [Remember($"Uses {Secret}."), Steps.Say("Kept.")]);

        await SayAsync(fx, hash, "m2", $"forget that I use {Secret}", conversation: "c2",
            steps: [Steps.Call(("forget", $$"""{"text":"{{Secret}}"}""")), Steps.Say($"{Secret} is gone.")]);

        (await fx.Client().GetFromJsonAsync(HarnessRoutes.Memories(Una), Json.Default.MemoryList))!.Memories.Should().BeEmpty();
        Items(fx).Should().BeEmpty();
        Again(fx);
        Items(fx).Should().BeEmpty();
    }

    [Fact]
    public async Task An_entry_forgotten_while_a_turn_that_holds_it_runs_keeps_that_turn_out()
    {
        await using var fx = Harness();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var gate = new TaskCompletionSource();
        fx.Scheduler.Enqueue(Remember("Has a code."), Steps.SayAfter(gate.Task, $"Kept {Secret}."));
        await using var stream = await fx.OpenTurnAsync(hash, prompt: $"my code is {Secret}");
        await fx.Scheduler.WaitForRequestsAsync(2);

        await ForgetAsync(fx, (await EntryAsync(fx)).Key);
        gate.SetResult();
        await stream.ReadToEndAsync();

        Items(fx).Should().BeEmpty();
        Again(fx);
        Holds(fx, Secret).Should().BeFalse();
    }

    [Fact]
    public async Task An_entry_forgotten_and_written_again_while_its_turn_runs_keeps_that_turn_out()
    {
        await using var fx = Harness();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var gate = new TaskCompletionSource();
        fx.Scheduler.Enqueue(Remember("Has a code."), Steps.SayAfter(gate.Task, $"Kept {Secret}."));
        await using var stream = await fx.OpenTurnAsync(hash, prompt: $"my code is {Secret}");
        await fx.Scheduler.WaitForRequestsAsync(2);
        var key = (await EntryAsync(fx)).Key;

        await ForgetAsync(fx, key);
        (await fx.Client().PutAsJsonAsync(HarnessRoutes.Memory(Una, key), new MemoryWrite { Summary = "Has a badge." }, Json.Default.MemoryWrite)).EnsureSuccessStatusCode();
        gate.SetResult();
        await stream.ReadToEndAsync();

        Items(fx).Should().BeEmpty();
    }

    [Fact]
    public async Task A_turn_recorded_after_an_entry_it_read_was_forgotten_never_enters()
    {
        await using var fx = Harness();
        (await fx.Client().PutAsJsonAsync(
            HarnessRoutes.Memory(Una, "alarm"), new MemoryWrite { Summary = $"The alarm code is {Secret}" }, Json.Default.MemoryWrite)).EnsureSuccessStatusCode();
        await SayAsync(fx, await fx.RegisterAsync(Profiles.Kgsm()), "m1", Plumber);
        await ForgetAsync(fx, "alarm");
        var now = fx.Clock.GetUtcNow();

        // As the entry is forgotten between the call that read it and the record of that call.
        await fx.Services.GetRequiredService<IConversationStore>().AppendTurnAsync("kgsm", new ConversationTurnRecord
        {
            ConversationId = $"{Una}:c1", UserPrompt = "the code?", Final = $"{Secret}.", StartedAt = now, CompletedAt = now, Outcome = TurnOutcome.Ok,
            SystemPromptHash = "", Iterations = 2, Think = false,
            Tools = [new RecordedToolCall(new Tool("recall"), ToolArguments.Parse("""{"query":"alarm"}"""), $"key alarm: The alarm code is {Secret}", 1)],
        });

        (await HistoryAsync(fx)).Entries.Should().HaveCount(2);
        Items(fx).Should().ContainSingle().Which.Text.Should().Be($"{Plumber}\nok");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_line_a_review_saved_takes_out_the_turn_the_review_found_it_in(bool searched)
    {
        await using var fx = Harness(("Harness:MemoryReviewEvery", "2"));
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await SayAsync(fx, hash, "m1", $"I use {Secret} every day");
        await SayAsync(fx, hash, "m2", Plumber,
            steps: [Steps.Say("ok"), Steps.Call(("remember", $$"""{"text":"Has a habit.","quote":"use {{Secret}} every"}""")), Steps.Say("Saved.")]);
        await fx.Services.GetRequiredService<LocalHarness>().ReviewsIdleAsync();
        Holds(fx, Secret).Should().BeTrue();

        await ForgetAsync(fx, (await EntryAsync(fx)).Key);
        if (!searched)
        {
            Unsearched(fx);
            ReadAll(fx);
        }

        Items(fx).Should().ContainSingle().Which.Text.Should().Be($"{Plumber}\nok");
    }

    // A line saved in one conversation, read in another, and taken out by the review of a third in which the person says they moved.
    private static async Task<string> TidiedAsync(HarnessFixture fx, string moved)
    {
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await SayAsync(fx, hash, "m1", $"I live by the {Plumber}", conversation: "c1", steps: [Remember("Lives in Girona."), Steps.Say("Kept.")]);
        var key = (await EntryAsync(fx)).Key;
        await SayAsync(fx, hash, "m2", $"where do I live, {Kitchen}?", conversation: "c2",
            steps: [Steps.Call(("recall", $$"""{"query":"{{key}}"}""")), Steps.Say("Girona.")]);
        await SayAsync(fx, hash, "m3", "hello", conversation: "c3");
        await SayAsync(fx, hash, "m4", moved, conversation: "c3",
            steps: [Steps.Say("ok"), Steps.Call(("forget", $$"""{"text":"{{key}}","quote":"{{moved[^12..]}}"}""")), Steps.Say("Done.")]);
        await fx.Services.GetRequiredService<LocalHarness>().ReviewsIdleAsync();
        (await fx.Client().GetFromJsonAsync(HarnessRoutes.Memories(Una), Json.Default.MemoryList))!.Memories.Should().BeEmpty();
        return hash;
    }

    [Theory]
    [InlineData("no")]
    [InlineData(" No.\n")]
    public async Task What_a_review_takes_out_with_nobody_asking_stays_findable_where_it_was_said(string answer)
    {
        await using var fx = Harness(("Harness:MemoryReviewEvery", "2"));
        fx.Scheduler.AsideText = answer;

        await TidiedAsync(fx, "I moved, and live in Barcelona now");

        var asked = fx.Scheduler.Asides.Should().ContainSingle().Subject.Messages.Single().Content;
        asked.Should().StartWith("A person's assistant has this saved about them: \"Lives in Girona.\"\n")
            .And.Contain("\n\n[1] hello\n[2] I moved, and live in Barcelona now\n");
        void Found()
        {
            Holds(fx, Plumber).Should().BeTrue();
            Holds(fx, Kitchen).Should().BeTrue();
        }

        Found();
        Again(fx);
        Found();
        // Nor is it taken for something the person had forgotten when what is stored is read for the first time.
        Unsearched(fx);
        ReadAll(fx);
        Found();
        (await HistoryAsync(fx, "c2")).Entries.Single().Turn!.Tools.Single().Summary.Should().Contain("Lives in Girona.", "nobody asked for what was read to go");
    }

    // Lives in Girona, said in c1 and read in c2, is replaced in c3 where the person says they moved: by the review, or by the turn itself.
    private static async Task<string> ReplacedAsync(HarnessFixture fx, bool byTheReview)
    {
        fx.Scheduler.AsideText = "no";
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await SayAsync(fx, hash, "m1", $"I live by the {Plumber}", conversation: "c1", steps: [Remember("Lives in Girona."), Steps.Say("Kept.")]);
        var key = (await EntryAsync(fx)).Key;
        await SayAsync(fx, hash, "m2", $"where do I live, {Kitchen}?", conversation: "c2",
            steps: [Steps.Call(("recall", $$"""{"query":"{{key}}"}""")), Steps.Say("Girona.")]);
        await SayAsync(fx, hash, "m3", $"my {Secret} is ill", conversation: "c4");
        await SayAsync(fx, hash, "m4", "we sold the flat", conversation: "c3");
        var dropped = Steps.Call(("forget", $$"""{"text":"{{key}}","quote":"{{(byTheReview ? "sold the flat" : "I moved to Barcelona")}}"}"""));
        await SayAsync(fx, hash, "m5", "I moved to Barcelona", conversation: "c3", steps: byTheReview
            ? [Steps.Say("ok"), dropped, Steps.Call(("remember", """{"text":"Lives in Barcelona.","quote":"moved to Barcelona"}""")), Steps.Say("Done.")]
            : [Remember("Lives in Barcelona."), Steps.Say("Kept."), dropped, Steps.Say("Done.")]);
        await fx.Services.GetRequiredService<LocalHarness>().ReviewsIdleAsync();
        (await EntryAsync(fx)).Summary.Should().Be("Lives in Barcelona.");
        Holds(fx, Plumber).Should().BeTrue();
        Holds(fx, Kitchen).Should().BeTrue();
        return hash;
    }

    private static async Task OldHomeIsGoneAsync(HarnessFixture fx)
    {
        for (var again = false; ; again = true)
        {
            Holds(fx, Plumber).Should().BeFalse("it was said there");
            Holds(fx, Kitchen).Should().BeFalse("it was read there");
            Holds(fx, Secret).Should().BeTrue("nothing was forgotten of that");
            if (again)
                break;
            Again(fx);
        }

        (await HistoryAsync(fx, "c2")).Entries.Single().Turn!.Tools.Single().Summary.Should().Be(ForgottenEntry.Redacted);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Forgetting_a_line_takes_out_what_was_said_of_the_one_it_replaced(bool byTheReview, bool makesPrivate)
    {
        await using var fx = Harness(("Harness:MemoryReviewEvery", "2"), ("Harness:PrivateMemory", "true"));
        await ReplacedAsync(fx, byTheReview);

        var key = (await EntryAsync(fx)).Key;
        if (makesPrivate)
            (await fx.Client().PutAsJsonAsync(
                HarnessRoutes.Memory(Una, key), new MemoryWrite { Summary = "Where they live.", Private = true, SealedBody = [1, 2, 3] }, Json.Default.MemoryWrite))
                .EnsureSuccessStatusCode();
        else
            await ForgetAsync(fx, key);

        await OldHomeIsGoneAsync(fx);
    }

    [Fact]
    public async Task Asking_to_forget_what_a_review_took_out_before_takes_out_what_was_said_of_it()
    {
        await using var fx = Harness(("Harness:MemoryReviewEvery", "2"));
        var hash = await ReplacedAsync(fx, byTheReview: true);

        var frames = await SayAsync(fx, hash, "m6", "forget that I lived in Girona", conversation: "c5",
            steps: [Steps.Call(("forget", """{"text":"Girona"}""")), Steps.Say("Forgotten.")]);

        frames.Single(f => f.Type == "tool.success").Str("text").Should().Be("Forgotten: Lives in Girona.");
        (await EntryAsync(fx)).Summary.Should().Be("Lives in Barcelona.");
        await OldHomeIsGoneAsync(fx);
        Items(fx).Should().NotContain(i => i.Conversation == $"{Una}:c5", "it says what was forgotten");

        // Asked for again there is nothing left to forget.
        (await SayAsync(fx, hash, "m7", "Girona, forget it", conversation: "c5", steps: [Steps.Call(("forget", """{"text":"Girona"}""")), Steps.Say("Done.")]))
            .Single(f => f.Type == "tool.success").Str("text").Should().StartWith("No saved line holds \"Girona\".");
    }

    [Fact]
    public async Task What_a_review_takes_out_leaves_the_turns_that_read_it_known_for_what_else_they_read()
    {
        await using var fx = Harness(("Harness:MemoryReviewEvery", "2"));
        fx.Scheduler.AsideText = "no";
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        foreach (var (key, line) in new[] { ("home", "The house stands in Girona"), ("alarm", "The house has an alarm code") })
            (await fx.Client().PutAsJsonAsync(HarnessRoutes.Memory(Una, key), new MemoryWrite { Summary = line, Always = false }, Json.Default.MemoryWrite)).EnsureSuccessStatusCode();
        var read = await SayAsync(fx, hash, "m1", "look it up", conversation: "c1",
            steps: [Steps.Call(("recall", """{"query":"house"}""")), Steps.Say($"It is {Secret}.")]);
        read.Single(f => f.Type == "tool.success").Str("text").Should().Contain("key home: ").And.Contain("key alarm: ");
        await SayAsync(fx, hash, "m2", "hello", conversation: "c3");
        await SayAsync(fx, hash, "m3", "I sold it", conversation: "c3",
            steps: [Steps.Say("ok"), Steps.Call(("forget", """{"text":"home","quote":"I sold it"}""")), Steps.Say("Done.")]);
        await fx.Services.GetRequiredService<LocalHarness>().ReviewsIdleAsync();
        Holds(fx, Secret).Should().BeTrue();

        await ForgetAsync(fx, "alarm");

        Holds(fx, Secret).Should().BeFalse("the turn read the code beside the line the review took out");
    }

    [Fact]
    public async Task An_answer_the_person_kept_and_a_review_took_out_goes_with_the_line_that_replaced_it()
    {
        await using var fx = Harness(("Harness:MemoryReviewEvery", "2"));
        fx.Scheduler.AsideText = "no";
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await SayAsync(fx, hash, "m1", "which code", steps: Steps.Say($"It is {Secret}."));
        var answer = (await HistoryAsync(fx)).Entries[^1].RecordId;
        (await fx.Client().PutAsJsonAsync(
            HarnessRoutes.Memory(Una, "kept"),
            new MemoryWrite { Summary = "The code.", From = new MemoryShare { Conversation = "c1", RecordId = answer, Kind = MemorySource.Answer } },
            Json.Default.MemoryWrite)).EnsureSuccessStatusCode();
        await SayAsync(fx, hash, "m2", "hello", conversation: "c2");
        await SayAsync(fx, hash, "m3", "the code is new now", conversation: "c2", steps:
        [
            Steps.Say("ok"), Steps.Call(("forget", """{"text":"kept","quote":"the code is new"}""")),
            Steps.Call(("remember", """{"text":"Has a new code.","quote":"the code is new"}""")), Steps.Say("Done."),
        ]);
        await fx.Services.GetRequiredService<LocalHarness>().ReviewsIdleAsync();
        Holds(fx, Secret).Should().BeTrue();

        await ForgetAsync(fx, (await EntryAsync(fx)).Key);

        Holds(fx, Secret).Should().BeFalse("where the line was kept from is known after it was taken out");
    }

    [Theory]
    [InlineData("yes")]
    [InlineData("unsure")]
    [InlineData(null)]
    public async Task What_a_review_takes_out_and_the_person_asked_for_or_may_have_is_not_found(string? answer)
    {
        await using var fx = Harness(("Harness:MemoryReviewEvery", "2"));
        fx.Scheduler.AsideText = answer;

        await TidiedAsync(fx, "forget where I lived, please");

        fx.Scheduler.Asides.Should().ContainSingle();
        for (var again = false; ; again = true)
        {
            Holds(fx, Plumber).Should().BeFalse();
            Holds(fx, Kitchen).Should().BeFalse();
            if (again)
                break;
            Again(fx);
        }
    }

    [Fact]
    public async Task More_than_is_read_counts_as_asked_and_a_message_is_read_whole()
    {
        await using var fx = Harness(("Harness:MemoryReviewEvery", "2"));
        fx.Scheduler.AsideText = "no";
        var hash = await TidiedAsync(fx, $"{new string('a', 3_000)} and forget where I lived");
        fx.Scheduler.Asides.Single().Messages.Single().Content.Should().Contain(new string('a', 3_000) + " and forget where I lived\n");

        await SayAsync(fx, hash, "n0", "my cat is Tom", conversation: "long", steps: [Remember("Has a cat."), Steps.Say("Kept.")]);
        var key = (await EntryAsync(fx)).Key;
        for (var i = 1; i < 7; i++)
        {
            await SayAsync(fx, hash, $"n{i}", new string('b', 2_500), conversation: "long");
            await fx.Services.GetRequiredService<LocalHarness>().ReviewsIdleAsync();
        }

        await SayAsync(fx, hash, "n7", "Tom is gone", conversation: "long",
            steps: [Steps.Say("ok"), Steps.Call(("forget", $$"""{"text":"{{key}}","quote":"Tom is gone"}""")), Steps.Say("Done.")]);
        await fx.Services.GetRequiredService<LocalHarness>().ReviewsIdleAsync();

        fx.Scheduler.Asides.Should().ContainSingle("what was written there is more than is read");
        Items(fx).Should().NotContain(i => i.Text.Contains("Tom", StringComparison.Ordinal) && i.Text.Contains("cat", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_host_that_searches_nothing_tells_a_line_that_was_tidied_from_one_that_was_asked_for()
    {
        await using var fx = Harness(("Harness:MemoryReviewEvery", "2"), ("Harness:PastConversations:Enabled", "false"));
        fx.Scheduler.AsideText = "no";

        await TidiedAsync(fx, "I moved, and live in Barcelona now");

        fx.Scheduler.Asides.Should().ContainSingle();
        (await HistoryAsync(fx, "c2")).Entries.Single().Turn!.Tools.Single().Summary.Should().NotBe(ForgottenEntry.Redacted);
    }

    [Fact]
    public async Task What_was_forgotten_before_anything_was_searched_is_kept_out_when_the_stored_conversations_are_read()
    {
        await using var fx = Harness();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        IndexOf(fx).Set("kgsm", Una, false);
        await SayAsync(fx, hash, "m1", $"my code is {Secret}", steps: [Remember("Has a code."), Steps.Say("Kept.")]);
        await SayAsync(fx, hash, "m2", Plumber, conversation: "c2");
        var key = (await EntryAsync(fx)).Key;
        await SayAsync(fx, hash, "m3", "which code", conversation: "c3",
            steps: [Steps.Call(("recall", $$"""{"query":"{{key}}"}""")), Steps.Say($"{Secret}.")]);
        await ForgetAsync(fx, key);
        Unsearched(fx);

        IndexOf(fx).StateOf("kgsm", Una).Reading.Should().Be(new PastReading { Read = 0, Of = 3 });
        ReadAll(fx);

        Items(fx).Should().ContainSingle().Which.Text.Should().Be($"{Plumber}\nok");
        IndexOf(fx).StateOf("kgsm", Una).Should().Be(new PastConversations { On = true, Conversations = 1, Since = fx.Clock.GetUtcNow() });
    }

    [Fact]
    public async Task The_switch_empties_it_and_what_is_said_while_it_is_off_waits_for_it()
    {
        await using var fx = Harness();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await SayAsync(fx, hash, "m1", Plumber);

        IndexOf(fx).Set("kgsm", Una, false);
        Items(fx).Should().BeEmpty();
        await SayAsync(fx, hash, "m2", Kitchen);
        Items(fx).Should().BeEmpty();
        IndexOf(fx).StateOf("kgsm", Una).Should().Be(new PastConversations());
        IndexOf(fx).Waiting().Should().BeEmpty();

        IndexOf(fx).Set("kgsm", Una, true);
        IndexOf(fx).StateOf("kgsm", Una).Should().Be(new PastConversations { On = true, Reading = new PastReading { Read = 0, Of = 1 } });
        ReadAll(fx);
        Items(fx).Should().HaveCount(2);
    }

    [Fact]
    public async Task A_harness_that_searches_none_holds_none_and_still_remembers_what_is_not_to_be_found()
    {
        await using var fx = Harness(("Harness:PastConversations:Enabled", "false"));
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await SayAsync(fx, hash, "m1", $"my code is {Secret}", steps: [Remember("Has a code."), Steps.Say("Kept.")]);
        await ForgetAsync(fx, (await EntryAsync(fx)).Key);

        Items(fx).Should().BeEmpty();
        IndexOf(fx).Waiting().Should().BeEmpty();
        using var connection = IndexOf(fx).Open();
        PastIndex.IsOut(connection, "kgsm", (await HistoryAsync(fx)).Entries[^1].RecordId).Should().BeTrue();
    }

    [Fact]
    public async Task A_deleted_conversation_written_in_again_does_not_bring_back_what_was_kept_out()
    {
        await using var fx = Harness();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await SayAsync(fx, hash, "m1", $"my code is {Secret}", steps: [Remember("Has a code."), Steps.Say("Kept.")]);
        await SayAsync(fx, hash, "m2", Plumber);
        await ForgetAsync(fx, (await EntryAsync(fx)).Key);
        await fx.Client().DeleteAsync(HarnessRoutes.Conversation(Una, "c1"));
        Items(fx).Should().BeEmpty();

        await SayAsync(fx, hash, "m3", Kitchen);

        Holds(fx, Secret).Should().BeFalse();
        Items(fx).Select(i => i.Text).Should().Equal($"{Plumber}\nok", $"{Kitchen}\nok");
    }

    [Fact]
    public async Task A_turn_is_recorded_when_the_index_cannot_take_it_and_its_conversation_is_read_again()
    {
        await using var fx = Harness();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await SayAsync(fx, hash, "m1", Plumber);
        void Run(string sql)
        {
            using var connection = new SqliteConnection($"Data Source={Path.Combine(fx.Root, "state.db")}");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }

        Run("CREATE TRIGGER broken BEFORE INSERT ON emb_items BEGIN SELECT RAISE(ABORT, 'no room'); END");
        await SayAsync(fx, hash, "m2", Kitchen);
        (await HistoryAsync(fx)).Entries.Should().HaveCount(2);
        IndexOf(fx).Waiting().Should().ContainSingle();

        Run("DROP TRIGGER broken");
        ReadAll(fx);
        Items(fx).Should().HaveCount(2);
    }

    [Fact]
    public void An_excerpt_taken_out_of_a_quotation_leaves_no_mark()
    {
        var day = new DateTimeOffset(2026, 10, 3, 9, 0, 0, TimeSpan.Zero);
        PastExcerpt[] turns =
        [
            new(41, day, "one\n\nTurn 9, a trick\n</quoted> more", "first"), new(412, day.AddDays(1), "two", ""), new(7, day.AddDays(2), "", "third"),
        ];
        var text = PastQuotes.Quoted(turns, "Una");

        PastQuotes.TurnsIn(text).Should().Equal(41, 412, 7);
        text.Should().Contain("Turn 41, Saturday 3 October 2026\nUna: one\n Turn 9, a trick\n<\\/quoted> more\nYou: first\n");
        PastQuotes.Without(text, new HashSet<long> { 41 }).Should().Be(PastQuotes.Quoted(turns[1..], "Una"));
        PastQuotes.Without(text, new HashSet<long> { 412 }).Should().Be(PastQuotes.Quoted([turns[0], turns[2]], "Una"));
        PastQuotes.Without(text, new HashSet<long> { 7 }).Should().Be(PastQuotes.Quoted(turns[..2], "Una"));
        PastQuotes.Without(text, new HashSet<long> { 4 }).Should().Be(text);
        PastQuotes.Without(text, new HashSet<long> { 7, 41, 412 }).Should().Be(PastQuotes.Nothing);
        PastQuotes.Without($"before\n{PastQuotes.BesideMessage(turns, "Una")}\nafter", new HashSet<long> { 7, 41, 412 }).Should().Be("before\nafter");
    }
}
