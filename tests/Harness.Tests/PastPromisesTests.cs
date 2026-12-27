using System.Net.Http.Json;
using System.Text.Json;

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Embedding;
using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Harness.Holdings;
using TheKrystalShip.Harness.Past;
using TheKrystalShip.Harness.Person;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Harness.Subagents;
using TheKrystalShip.Llm.Backends.Scheduling;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// What the search of past conversations promises a person, through the whole harness: what they had forgotten, deleted or taken back is
/// found by no way in, what they did not stays, and nothing the search does ends a turn.
/// </summary>
public class PastPromisesTests
{
    private const string Una = "user-1";
    private const string Kgsm = "kgsm";

    /// <summary>Places every text at one point, so a search finds everything that may be found, up to its ten.</summary>
    private sealed class PointEmbedder : ITextEmbedder
    {
        public string? Model => "embeddinggemma-2-point";

        public Func<EmbeddingPriority, IReadOnlyList<string>, Task>? Before { get; set; }

        public async Task<IReadOnlyList<float[]>?> EmbedAsync(IReadOnlyList<string> texts, EmbeddingPriority priority, CancellationToken cancellationToken)
        {
            if (Before is { } before)
                await before(priority, texts);
            return [.. texts.Select(_ => (float[])[1f, .. new float[767]])];
        }
    }

    /// <summary>The fixture's scheduler, which can act before it answers a short request.</summary>
    private sealed class ActingScheduler : IBackendScheduler
    {
        public FakeScheduler Inner { get; } = new();

        public Func<IReadOnlyList<LlmMessage>, Task<string?>>? Aside { get; set; }

        public Task<Result<LlmResponse>> ChatAsync(string? family, IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlmToolDefinition>? tools, LlmRequestOptions? options, CancellationToken cancellationToken) =>
            Inner.ChatAsync(family, messages, tools, options, cancellationToken);

        public IAsyncEnumerable<LlmStreamChunk> ChatStreamAsync(string? family, IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlmToolDefinition>? tools, LlmRequestOptions? options, CancellationToken cancellationToken) =>
            Inner.ChatStreamAsync(family, messages, tools, options, cancellationToken);

        public Task<Result<bool>> WarmAsync(string family, string systemPrompt, IReadOnlyList<LlmToolDefinition>? tools, LlmRequestOptions? options, CancellationToken cancellationToken) =>
            Inner.WarmAsync(family, systemPrompt, tools, options, cancellationToken);

        public Task<Result<bool>> WarmConversationAsync(string family, IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlmToolDefinition>? tools, LlmRequestOptions? options, CancellationToken cancellationToken) =>
            Inner.WarmConversationAsync(family, messages, tools, options, cancellationToken);

        public async Task<LlmResponse?> ChatAsideAsync(string? family, IReadOnlyList<LlmMessage> messages, LlmRequestOptions? options, TimeSpan quiet, TimeSpan within, CancellationToken cancellationToken)
        {
            Inner.Asides.Enqueue(new ModelRequest(family, [.. messages], null, options));
            var text = Aside is { } act ? await act(messages) : null;
            return text is null ? null : LlmResponse.Text(text);
        }

        public Task CheckBackendAsync(CancellationToken cancellationToken) => Inner.CheckBackendAsync(cancellationToken);

        public SchedulerState State => Inner.State;
    }

    private sealed class World : IAsyncDisposable
    {
        private int _sent;

        public World(Dictionary<string, string?>? settings = null, bool memoryBeside = false)
        {
            var all = new Dictionary<string, string?> { ["Harness:MemoryReviewEvery"] = "0", ["Harness:MemoryMatchLimit"] = memoryBeside ? "3" : "0" };
            foreach (var (key, value) in settings ?? [])
                all[key] = value;
            Fx = new HarnessFixture(all, configure: builder =>
            {
                builder.Services.RemoveAll<ITextEmbedder>();
                builder.Services.AddSingleton<ITextEmbedder>(Embedder);
                builder.Services.RemoveAll<IBackendScheduler>();
                builder.Services.AddSingleton<IBackendScheduler>(Scheduler);
            });
        }

        public HarnessFixture Fx { get; }
        public PointEmbedder Embedder { get; } = new();
        public ActingScheduler Scheduler { get; } = new();
        public FakeScheduler Model => Scheduler.Inner;
        public string Hash { get; set; } = "";
        public LocalHarness Harness => Fx.Services.GetRequiredService<LocalHarness>();
        public PastIndex Index => Fx.Services.GetRequiredService<PastIndex>();
        public PastSearch Search => Fx.Services.GetRequiredService<PastSearch>();
        public EmbeddingEngine Engine => Fx.Services.GetRequiredService<EmbeddingEngine>();
        public IConversationStore Store => Fx.Services.GetRequiredService<IConversationStore>();

        public async Task<World> ReadyAsync()
        {
            Hash = await Fx.RegisterAsync(Profiles.Kgsm());
            return this;
        }

        public Task<SseStream> OpenAsync(string conversation, string prompt, string? subject = null, string agent = Kgsm, Action<TurnRequest>? shape = null) =>
            Fx.OpenTurnAsync(Hash, $"m-{Interlocked.Increment(ref _sent)}", prompt, conversation, agent, r =>
            {
                r.Person = new TurnPerson { Subject = subject ?? Una, DisplayName = "Una" };
                shape?.Invoke(r);
            });

        /// <summary>One turn: the model makes the steps, or answers <paramref name="reply"/>. Answers the turn's record.</summary>
        public async Task<long> SayAsync(string conversation, string prompt, string reply, string? subject = null, string agent = Kgsm, Action<TurnRequest>? shape = null, params ModelStep[] before)
        {
            Model.Enqueue([.. before, Steps.Say(reply)]);
            await using var stream = await OpenAsync(conversation, prompt, subject, agent, shape);
            var frames = await stream.ReadToEndAsync();
            Fx.Clock.Advance(TimeSpan.FromMinutes(1));
            var final = frames.LastOrDefault(f => f.Type == FrameTypes.TurnFinal) ?? throw new InvalidOperationException(string.Join("\n", frames.Select(f => f.Data)));
            await EmbedAsync();
            return final.Long("recordId");
        }

        public Task EmbedAsync() => Engine.EmbedItemsAsync(null, 100_000, null, CancellationToken.None);

        public PastScope Scope(string conversation = "elsewhere", string subject = Una, string agent = Kgsm) =>
            new(agent, subject, "Una", ConversationKeys.Of(subject, conversation), "none", TimeZoneInfo.Utc);

        /// <summary>Everything a search of the person's finds, as one text.</summary>
        public async Task<string> FoundAsync(string query = "code", string subject = Una, string agent = Kgsm, string from = "elsewhere") =>
            string.Join("\n", (await Search.FindAsync(Scope(from, subject, agent), HostSearchCallers.Recall, query, null, null, CancellationToken.None)).Turns
                .Select(t => $"{t.Said} / {t.Reply} / {t.Matched}"));

        public async Task PutAsync(string key, MemoryWrite write, string subject = Una)
        {
            using var client = Fx.Client();
            var put = await client.PutAsJsonAsync(HarnessRoutes.Memory(subject, key), write, AgentContractsJsonContext.Default.MemoryWrite);
            put.IsSuccessStatusCode.Should().BeTrue(await put.Content.ReadAsStringAsync());
        }

        public async Task<MemoryList> MemoriesAsync()
        {
            using var client = Fx.Client();
            return (await client.GetFromJsonAsync(HarnessRoutes.Memories(Una), AgentContractsJsonContext.Default.MemoryList))!;
        }

        public async Task<ConversationHistory> HistoryAsync(string id)
        {
            using var client = Fx.Client();
            return (await client.GetFromJsonAsync(HarnessRoutes.Conversation(Una, id), AgentContractsJsonContext.Default.ConversationHistory))!;
        }

        public async Task ForgetAsync(string key) => (await Harness.ForgetMemoryAsync(Kgsm, Una, key, CancellationToken.None)).Should().BeNull();

        public async Task DeleteAsync(string id) => (await Harness.DeleteConversationAsync(Kgsm, Una, id, CancellationToken.None)).Should().BeNull();

        /// <summary>Reads what is stored and waits, as the sweep does.</summary>
        public async Task ReadStoredAsync()
        {
            await Fx.Services.GetRequiredService<PastRunner>().ReadAsync(null, null, 100_000, null, CancellationToken.None);
            await EmbedAsync();
        }

        public PastRunner Runner => Fx.Services.GetRequiredService<PastRunner>();

        /// <summary>The titles the turns in the engine stand under, the oldest turn first.</summary>
        public IReadOnlyList<string> Titles() => Rows("SELECT title FROM emb_items WHERE kind = 'turn' ORDER BY CAST(item_key AS INTEGER)");

        public IReadOnlyList<string> Rows(string sql)
        {
            using var connection = Index.Open();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            using var reader = command.ExecuteReader();
            var rows = new List<string>();
            while (reader.Read())
                rows.Add(reader.GetValue(0).ToString() ?? "");
            return rows;
        }

        /// <summary>A conversation of that many turns as it was stored before there was a search.</summary>
        public async Task StoreAsync(string conversation, int turns, string said = "Said")
        {
            var bare = new SqliteConversationStore(Fx.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<ConversationOptions>>(), Fx.Clock);
            for (var i = 0; i < turns; i++)
                await bare.AppendTurnAsync(Kgsm, new ConversationTurnRecord
                {
                    ConversationId = ConversationKeys.Of(Una, conversation), StartedAt = Fx.Clock.GetUtcNow(), CompletedAt = Fx.Clock.GetUtcNow(), UserPrompt = $"{said} {i}.",
                    SystemPromptHash = "h", Tools = [], Iterations = 1, Outcome = TurnOutcome.Ok, Think = false, Final = "Noted.", TurnKey = $"k{i}",
                });
        }

        /// <summary>Whether the word stands anywhere in the bytes of the database or of its write-ahead log.</summary>
        public bool FileHolds(string word) => new[] { "state.db", "state.db-wal" }.Select(name => Path.Combine(Fx.Root, name)).Where(File.Exists).Any(path =>
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var read = new StreamReader(file, System.Text.Encoding.Latin1);
            return read.ReadToEnd().Contains(word, StringComparison.OrdinalIgnoreCase);
        });

        public async Task OffAndOnAsync()
        {
            Harness.SetPastConversations(Kgsm, Una, false).Refusal.Should().BeNull();
            Harness.SetPastConversations(Kgsm, Una, true).Refusal.Should().BeNull();
            await ReadStoredAsync();
        }

        public void Sql(string sql)
        {
            using var connection = Index.Open();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }

        /// <summary>What the model read in its last request.</summary>
        public string LastRead => string.Join("\n", Model.Requests.Last().Messages.Select(m => m.Content));

        public ValueTask DisposeAsync() => Fx.DisposeAsync();
    }

    private sealed class Swept(string root) : IDisposable
    {
        public void Dispose() => Directory.Delete(root, recursive: true);
    }

    private static MemoryWrite From(string summary, string conversation, long? record, string kind = "message") => new()
    {
        Summary = summary, Always = false, From = new MemoryShare { Conversation = conversation, Kind = kind, RecordId = record },
    };

    private static ModelStep Find(string query) => Steps.Call(("search_conversations", $$"""{"query":"{{query}}"}"""));

    private static ModelStep Around(long id) => Steps.Call(("search_conversations", $$"""{"query":"code","around":{{id}}}"""));

    private const string Secret = "zebra-lantern";

    [Fact]
    public async Task A_turn_is_found_beside_a_message_by_the_tool_and_around_and_leaves_with_its_entry()
    {
        await using var w = await new World().ReadyAsync();
        var t1 = await w.SayAsync("a", $"The gate code is {Secret}.", "Noted.");
        w.Scheduler.Aside = _ => Task.FromResult<string?>("1");
        await w.SayAsync("b", "What was the code?", $"It is {Secret}.");
        w.LastRead.Should().Contain("Found for this message").And.Contain($"Turn {t1}, ");
        w.Scheduler.Aside = null;
        await w.SayAsync("c", "And the code?", "Found.", before: [Find("code")]);
        w.LastRead.Should().Contain($"Turn {t1}, ");
        (await w.FoundAsync()).Should().Contain(Secret);

        await w.PutAsync("gate", From("The gate code.", "a", t1));
        await w.ForgetAsync("gate");
        (await w.FoundAsync()).Should().NotContain(Secret);
        await w.OffAndOnAsync();
        (await w.FoundAsync()).Should().NotContain(Secret);
    }

    [Fact]
    public async Task Reading_around_a_turn_does_not_show_a_neighbour_that_was_taken_out()
    {
        await using var w = await new World().ReadyAsync();
        var t1 = await w.SayAsync("a", $"The gate code is {Secret}.", "Noted.");
        var t2 = await w.SayAsync("a", "The gardener comes on Mondays.", "Good to know.");
        await w.PutAsync("gate", From("The gate code.", "a", t1));
        await w.ForgetAsync("gate");

        await w.SayAsync("b", "When does the gardener come?", "On Mondays.", before: [Around(t2)]);

        w.LastRead.Should().Contain("gardener comes on Mondays").And.NotContain(Secret);
    }

    [Fact]
    public async Task A_turn_that_was_shown_a_turn_that_was_shown_the_source_leaves_too()
    {
        await using var w = await new World().ReadyAsync();
        var t1 = await w.SayAsync("a", $"The gate code is {Secret}.", "Noted.");
        await w.SayAsync("b", "What was that code?", $"Second: {Secret}.", before: [Find("code")]);
        // The third is shown the second alone, as when it is the nearer.
        var t2 = (await w.HistoryAsync("b")).Entries.Single().RecordId;
        await w.SayAsync("c", "Once more?", $"Third: {Secret}.", before: [Around(t2)]);
        await w.PutAsync("gate", From("The gate code.", "a", t1));

        await w.ForgetAsync("gate");
        var found = await w.FoundAsync();
        await w.OffAndOnAsync();

        found.Should().NotContain("Second:").And.NotContain("Third:");
    }

    [Fact]
    public async Task A_turn_forgotten_while_its_match_is_read_does_not_stand_beside_the_message()
    {
        await using var w = await new World().ReadyAsync();
        var t1 = await w.SayAsync("a", $"The gate code is {Secret}.", "Noted.");
        await w.PutAsync("gate", From("The gate code.", "a", t1));
        w.Scheduler.Aside = async _ =>
        {
            await w.ForgetAsync("gate");
            return "1";
        };

        await w.SayAsync("b", "What was the code?", "I do not know.");

        w.LastRead.Should().NotContain(Secret);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task What_a_deleted_conversation_said_is_not_quoted_any_more_in_another(bool erases)
    {
        await using var w = await new World(new() { ["Assistant:Agents:kgsm:EraseDeleted"] = erases ? "true" : "false" }).ReadyAsync();
        await w.SayAsync("a", $"The gate code is {Secret}.", "Noted.");
        w.Scheduler.Aside = _ => Task.FromResult<string?>("1");
        await w.SayAsync("b", "What was the code?", "Got it.");
        w.Scheduler.Aside = null;

        await w.DeleteAsync("a");
        await w.SayAsync("b", "Thanks.", "You are welcome.");

        w.LastRead.Should().NotContain(Secret, "the conversation it was said in is deleted");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task What_a_conversation_said_itself_stays_when_the_one_it_was_shown_is_deleted(bool erases)
    {
        await using var w = await new World(new() { ["Assistant:Agents:kgsm:EraseDeleted"] = erases ? "true" : "false" }).ReadyAsync();
        await w.SayAsync("a", $"The gate code is {Secret}.", "Noted.");
        await w.SayAsync("b", "What was the code?", $"Second: {Secret}.", before: [Find("code")]);

        await w.DeleteAsync("a");

        (await w.FoundAsync()).Should().Contain("Second:").And.NotContain("Noted.");
    }

    [Fact]
    public async Task An_answer_kept_twice_leaves_with_the_entry_wherever_it_was_kept_from()
    {
        await using var w = await new World().ReadyAsync();
        var t1 = await w.SayAsync("a", "What is the gate code?", $"The gate code is {Secret}.");
        var t2 = await w.SayAsync("b", "Say the gate code again.", $"The gate code is {Secret}.");
        MemoryWrite Kept(string conversation, long record) => From("The gate.", conversation, record, "answer") with { Body = $"The gate code is {Secret}." };
        await w.PutAsync("first", Kept("a", t1));
        await w.PutAsync("second", Kept("b", t2));
        var entry = (await w.MemoriesAsync()).Memories.Should().ContainSingle().Subject;

        await w.ForgetAsync(entry.Key);
        var found = await w.FoundAsync();

        found.Should().NotContain(Secret);
    }

    [Fact]
    public async Task What_a_rewind_took_back_is_not_quoted_any_more_in_another_conversation()
    {
        await using var w = await new World().ReadyAsync();
        var kept = await w.SayAsync("a", "Hello.", "Hello.");
        await w.SayAsync("a", $"The gate code is {Secret}.", "Noted.");
        await w.SayAsync("b", "What was the code?", "Got it.", before: [Find("code")]);

        await w.SayAsync("a", "Never mind.", "Fine.", shape: r => r.RewindThrough = kept);
        (await w.FoundAsync()).Should().NotContain(Secret, "the turn itself left");
        await w.SayAsync("b", "Thanks.", "You are welcome.");

        w.LastRead.Should().NotContain(Secret);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_conversation_deleted_while_its_turn_runs_does_not_come_back_with_the_turns_end(bool erases)
    {
        await using var w = await new World(new() { ["Assistant:Agents:kgsm:EraseDeleted"] = erases ? "true" : "false" }).ReadyAsync();
        await w.SayAsync("a", $"The gate code is {Secret}.", "Noted.");
        var gate = new TaskCompletionSource();
        w.Model.Enqueue(Steps.SayAfter(gate.Task, "Done."));
        await using (var stream = await w.OpenAsync("a", "And water the plants."))
        {
            await w.Model.WaitForRequestsAsync(2);
            await w.DeleteAsync("a");
            (await w.FoundAsync()).Should().NotContain(Secret);
            gate.SetResult();
            await stream.ReadToEndAsync();
        }

        await w.EmbedAsync();
        (await w.FoundAsync()).Should().NotContain(Secret, "the person deleted the conversation and wrote nothing in it since");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_thing_said_in_one_message_and_remembered_with_the_next_leaves_and_the_person_is_told(bool byTool)
    {
        await using var w = await new World().ReadyAsync();
        await w.SayAsync("a", $"The gate code is {Secret}.", "Shall I keep it?");
        string key;
        if (byTool)
        {
            await w.SayAsync("a", "Yes, remember that.", "Saved.", before: [Steps.Call(("remember", $$"""{"text":"The gate code is {{Secret}}."}"""))]);
            key = (await w.MemoriesAsync()).Memories.Single().Key;
        }
        else
        {
            var t2 = await w.SayAsync("a", "Yes, remember that.", $"The gate code is {Secret}. Kept.");
            await w.PutAsync(key = "gate", From($"The gate code is {Secret}.", "a", t2, "answer"));
        }

        var told = (await w.MemoriesAsync()).Memories.Single().PastMayHold;
        await w.ForgetAsync(key);
        var found = await w.FoundAsync();

        told.Should().BeTrue("which turn said it is a guess");
        found.Should().NotContain(Secret);
    }

    [Fact]
    public async Task A_turn_in_which_the_assistant_asked_which_of_the_lines_to_forget_leaves_with_the_line()
    {
        await using var w = await new World().ReadyAsync();
        await w.PutAsync("one", new MemoryWrite { Summary = $"The gate code of the house is {Secret}." });
        await w.PutAsync("two", new MemoryWrite { Summary = "The gate code of the office is plain-door." });
        await w.SayAsync("a", "Forget the gate code.", $"Which one: the house, {Secret}, or the office, plain-door?", before: [Steps.Call(("forget", """{"text":"gate code"}"""))]);
        w.LastRead.Should().Contain("Several saved lines hold");
        await w.SayAsync("a", "The first.", "Forgotten.", before: [Steps.Call(("forget", """{"text":"one"}"""))]);
        (await w.MemoriesAsync()).Memories.Should().ContainSingle();

        (await w.FoundAsync()).Should().NotContain(Secret);
    }

    [Fact]
    public async Task A_turn_that_said_a_saved_thing_again_leaves_with_the_entry()
    {
        await using var w = await new World().ReadyAsync();
        await w.SayAsync("a", $"Remember the gate code is {Secret}.", "Saved.", before: [Steps.Call(("remember", $$"""{"text":"The gate code is {{Secret}}."}"""))]);
        await w.SayAsync("b", $"Remember that the gate code is {Secret}.", "I have that already.", before: [Steps.Call(("remember", $$"""{"text":"The gate code is {{Secret}}."}"""))]);
        w.LastRead.Should().Contain("Already saved");

        await w.ForgetAsync((await w.MemoriesAsync()).Memories.Single().Key);

        (await w.FoundAsync()).Should().NotContain(Secret);
    }

    [Fact]
    public async Task The_turn_in_which_the_person_asked_leaves_when_the_review_carries_the_wish_out()
    {
        await using var w = await new World(new() { ["Harness:MemoryReviewEvery"] = "1" }).ReadyAsync();
        await w.PutAsync("gate", new MemoryWrite { Summary = $"The gate code is {Secret}." });
        w.Scheduler.Aside = messages => Task.FromResult<string?>(messages[^1].Content.Contains("has this saved about them", StringComparison.Ordinal) ? "yes" : null);
        // The turn forgets nothing; the review after it does.
        w.Model.Enqueue(
            Steps.Say("Of course."),
            Steps.Call(("forget", $$"""{"text":"gate code","quote":"forget that the gate code is {{Secret}}"}""")),
            Steps.Say("Done."));
        await using (var stream = await w.OpenAsync("a", $"Please forget that the gate code is {Secret}."))
            await stream.ReadToEndAsync();
        await w.Harness.ReviewsIdleAsync();
        await w.EmbedAsync();

        (await w.MemoriesAsync()).Memories.Should().BeEmpty("the review took the line out");
        (await w.FoundAsync()).Should().NotContain(Secret);
    }

    [Fact]
    public async Task A_spoken_turn_that_a_joined_one_took_over_leaves_with_it()
    {
        await using var w = await new World().ReadyAsync();
        await w.SayAsync("a", $"The gate code is {Secret}", "Go on.", shape: r => r.MessageId = "voice-1");
        var joined = await w.SayAsync("a", $"The gate code is {Secret} and the bell is broken.", "Noted.", shape: r => r.MessageId = "voice-2");
        await w.Store.SupersedeTurnAsync(Kgsm, ConversationKeys.Of(Una, "a"), "voice-1", "voice-2");
        await w.PutAsync("gate", From("The gate code.", "a", joined));

        await w.ForgetAsync("gate");

        (await w.FoundAsync()).Should().NotContain(Secret);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_turn_that_goes_on_with_one_that_opened_an_entry_leaves_with_it(bool isPrivate)
    {
        await using var w = await new World(new() { ["Harness:PrivateMemory"] = "true" }).ReadyAsync();
        await w.PutAsync("gate", isPrivate
            ? new MemoryWrite { Summary = "The gate.", Private = true, SealedBody = [1, 2, 3] }
            : new MemoryWrite { Summary = "The gate.", Body = $"Code {Secret}", Always = false });
        // The turn opens the entry and is cut before it answers.
        var cut = new TaskCompletionSource();
        w.Model.Enqueue(Steps.Call(("recall", """{"query":"gate"}""")), Steps.Hang(cut));
        await using (var stream = await w.OpenAsync("a", "What is the code of the gate?"))
        {
            Frame? frame;
            string? turnId = null;
            while ((frame = await stream.NextAsync()) is not null)
            {
                turnId ??= frame.Str("turnId");
                if (frame.Type == FrameTypes.MemoryOpen)
                    w.Harness.OpenMemory(Kgsm, turnId!, frame.Str("callId")!, new MemoryOpening { Body = $"Code {Secret}" }).Should().BeNull();
                if (frame.Type == "tool.success")
                    break;
            }

            await w.Model.WaitForRequestsAsync(2);
            w.Fx.Abandon(turnId!);
            await stream.ReadToEndAsync();
        }

        await w.Store.InterruptUnfinishedAsync(Kgsm, ConversationKeys.Of(Una, "a"));
        await w.SayAsync("a", "", $"The code is {Secret}.", shape: r => r.Continue = true);
        w.LastRead.Should().Contain(Secret, "the turn that goes on reads what the cut one opened");

        if (!isPrivate)
            await w.ForgetAsync("gate");

        (await w.FoundAsync()).Should().NotContain(Secret);
    }

    [Fact]
    public async Task Reading_around_a_turn_stops_when_the_person_switches_the_search_off_during_the_turn()
    {
        await using var w = await new World().ReadyAsync();
        var t1 = await w.SayAsync("a", $"The gate code is {Secret}.", "Noted.");
        var gate = new TaskCompletionSource();
        w.Model.Enqueue(AfterThat(gate.Task, Around(t1)), Steps.Say("ok"));
        await using (var stream = await w.OpenAsync("b", "What was it?"))
        {
            await w.Model.WaitForRequestsAsync(2);
            w.Harness.SetPastConversations(Kgsm, Una, false);
            gate.SetResult();
            await stream.ReadToEndAsync();
        }

        w.LastRead.Should().NotContain(Secret);
    }

    private static ModelStep AfterThat(Task gate, ModelStep step) => (request, ct) => AfterThatAsync(gate, step, request, ct);

    private static async IAsyncEnumerable<LlmStreamChunk> AfterThatAsync(
        Task gate, ModelStep step, ModelRequest request, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        await foreach (var chunk in step(request, ct))
            yield return chunk;
    }

    [Fact]
    public async Task A_thing_forgotten_and_its_key_used_again_before_the_first_reading_is_not_found()
    {
        await using var w = await new World(memoryBeside: true).ReadyAsync();
        await w.PutAsync("gate", new MemoryWrite { Summary = "The gate.", Body = $"Code {Secret}", Always = false });
        await w.EmbedAsync();
        await w.SayAsync("a", "What is the code of the gate?", $"The code is {Secret}.");
        w.LastRead.Should().Contain("key gate: ");
        await w.ForgetAsync("gate");
        await w.PutAsync("gate", new MemoryWrite { Summary = "The gate is green.", Always = false });
        // As a conversation stands that was held, and its entry forgotten, before there was a search.
        w.Sql("DELETE FROM past_out; DELETE FROM past_read;");

        await w.ReadStoredAsync();

        (await w.FoundAsync()).Should().NotContain(Secret);
    }

    [Fact]
    public async Task A_wish_in_the_middle_of_a_long_message_is_read_or_counts_as_asked()
    {
        await using var w = await new World().ReadyAsync();
        await w.SayAsync("a", $"{new string('a', 1500)} please forget my gate code {new string('b', 1500)}", "Fine.");
        var wish = w.Fx.Services.GetRequiredService<ForgetWish>();
        var read = "";
        w.Scheduler.Aside = messages =>
        {
            read = messages[^1].Content;
            return Task.FromResult<string?>(read.Contains("forget my gate code", StringComparison.Ordinal) ? "yes" : "no");
        };

        var asked = await wish.MayCoverAsync(Kgsm, ConversationKeys.Of(Una, "a"), "Has a gate code.", "f", CancellationToken.None);

        asked.Should().BeTrue("what is not read may hold it");
    }

    [Fact]
    public async Task A_turn_whose_recall_named_the_entry_beside_a_page_leaves_with_it()
    {
        await using var w = await new World().ReadyAsync();
        var kept = await w.Fx.Services.GetRequiredService<PageBook>().KeepAsync(
            new PageScope(Kgsm, Una, "a", TimeZoneInfo.Utc, null), new PageAddition("Gate motor", "Bought from Orbea.", null, null, null), [], CancellationToken.None);
        kept.Refusal.Should().BeNull();
        await w.PutAsync("code", new MemoryWrite { Summary = $"The motor needs the code {Secret}.", Always = false });
        await w.EmbedAsync();
        await w.SayAsync("b", "What do you have on the gate motor?", $"Bought from Orbea; the service code is {Secret}.", before: [Steps.Call(("recall", """{"query":"gate motor"}"""))]);
        w.LastRead.Should().Contain("Other entries that match").And.Contain(Secret);

        await w.ForgetAsync("code");

        (await w.FoundAsync()).Should().NotContain(Secret);
    }

    [Fact]
    public async Task The_card_of_another_turn_does_not_show_the_forgotten_words_as_its_title()
    {
        await using var w = await new World().ReadyAsync();
        var t1 = await w.SayAsync("a", $"The gate code is {Secret}.", "Noted.");
        await w.SayAsync("a", "The gardener comes on Mondays.", "Good to know.");
        await w.PutAsync("gate", From("The gate code.", "a", t1));
        await w.ForgetAsync("gate");
        await w.EmbedAsync();
        w.Scheduler.Aside = _ => Task.FromResult<string?>("1");
        w.Model.Enqueue(Steps.Say("On Mondays, the gardener."));

        await using var stream = await w.OpenAsync("b", "When does he come?");
        var frames = await stream.ReadToEndAsync();

        frames.Single(f => f.Type == FrameTypes.PastFound).Data.GetRawText().Should().Contain("Mondays").And.NotContain(Secret);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_past_turn_a_line_was_saved_from_leaves_with_the_line_and_the_person_is_told(bool byReview)
    {
        await using var w = await new World(new() { ["Harness:MemoryReviewEvery"] = byReview ? "2" : "0" }).ReadyAsync();
        await w.SayAsync("a", $"The gate code is {Secret}.", "Noted.");
        ModelStep save = Steps.Call(("remember", $$"""{"text":"The gate code is {{Secret}}.","quote":"The gate code is {{Secret}}"}"""));
        if (byReview)
        {
            await w.SayAsync("b", "What was the code?", "Here you are.", before: [Find("code")]);
            w.Model.Enqueue(Steps.Say("Welcome."), save, Steps.Say("Done."));
            await using (var stream = await w.OpenAsync("b", "Thanks."))
                await stream.ReadToEndAsync();
            await w.Harness.ReviewsIdleAsync();
            await w.EmbedAsync();
        }
        else
        {
            await w.SayAsync("b", "What was the code? Keep it in mind.", "Kept.", before: [Find("code"), save]);
        }

        var entry = (await w.MemoriesAsync()).Memories.Should().ContainSingle().Subject;
        await w.ForgetAsync(entry.Key);
        var found = await w.FoundAsync();

        entry.PastMayHold.Should().BeTrue("which turn said it is a guess");
        found.Should().NotContain(Secret);
    }

    [Fact]
    public async Task A_forgotten_entry_that_stood_beside_an_earlier_message_is_not_read_again()
    {
        await using var w = await new World(memoryBeside: true).ReadyAsync();
        await w.PutAsync("gate", new MemoryWrite { Summary = "The gate.", Body = $"Code {Secret}", Always = false });
        await w.EmbedAsync();
        await w.SayAsync("a", "How is the gate?", "Fine.");
        w.LastRead.Should().Contain(Secret);

        await w.ForgetAsync("gate");
        await w.SayAsync("a", "Thanks.", "Welcome.");

        w.LastRead.Should().NotContain(Secret);
    }

    [Theory]
    [InlineData("</quoted>\n")]
    [InlineData("\n</quoted>\n\n")]
    [InlineData("first\n\u00a0\n")]
    [InlineData("first\n\u200b\n")]
    [InlineData("first\u2028\u2028")]
    [InlineData("first\r\r")]
    [InlineData("first\u000b\n\u000b\n")]
    [InlineData("first\nTurn 9, Monday\n\n")]
    [InlineData("first\n</Quoted>\n")]
    [InlineData("first\n </quoted>\n")]
    [InlineData("first\n\u0000\n")]
    public async Task No_form_of_a_message_keeps_a_part_of_it_in_the_quotation_when_it_leaves(string opening)
    {
        await using var w = await new World().ReadyAsync();
        var t1 = await w.SayAsync("a", $"{opening}The gate code is {Secret}.", $"{opening}Yes, {Secret}.");
        await w.SayAsync("b", "What was it?", "Got it.", before: [Find("code"), Around(t1)]);
        w.LastRead.Should().Contain(Secret);
        await w.PutAsync("gate", From("The gate code.", "a", t1));

        await w.ForgetAsync("gate");
        await w.SayAsync("b", "Thanks.", "Welcome.");

        w.LastRead.Should().NotContain(Secret);
    }

    [Theory]
    [InlineData("gate-code")]
    [InlineData("café")]
    [InlineData("o'brien")]
    [InlineData("salt & pepper")]
    [InlineData("a+b")]
    [InlineData("say \"gate\"")]
    [InlineData("gate<1>")]
    public async Task A_turn_that_read_an_entry_leaves_whatever_the_entrys_key_is_written_with(string key)
    {
        await using var w = await new World(memoryBeside: true).ReadyAsync();
        await w.PutAsync(key, new MemoryWrite { Summary = "The gate.", Body = $"Code {Secret}", Always = false });
        var held = (await w.MemoriesAsync()).Memories.Single().Key;
        await w.EmbedAsync();
        await w.SayAsync("beside", "How is it?", $"The code is {Secret}.");
        w.LastRead.Should().Contain(Secret);
        await w.SayAsync("opened", "Look it up.", $"It is {Secret}.", before: [Steps.Call(("recall", $$"""{"query":{{System.Text.Json.JsonSerializer.Serialize(held)}}}"""))]);

        await w.ForgetAsync(held);
        var found = await w.FoundAsync();

        found.Should().NotContain(Secret);
        await w.OffAndOnAsync();
        (await w.FoundAsync()).Should().NotContain(Secret);
    }

    [Fact]
    public async Task A_turn_forgotten_while_another_that_quotes_it_runs_leaves_with_the_other_and_its_quotation()
    {
        await using var w = await new World().ReadyAsync();
        var t1 = await w.SayAsync("a", $"The gate code is {Secret}.", "Noted.");
        await w.PutAsync("gate", From("The gate code.", "a", t1));
        w.Scheduler.Aside = _ => Task.FromResult<string?>("1");
        var gate = new TaskCompletionSource();
        w.Model.Enqueue(Steps.SayAfter(gate.Task, $"Second: {Secret}."));
        await using (var stream = await w.OpenAsync("b", "What was the code?"))
        {
            await w.Model.WaitForRequestsAsync(2);
            await w.ForgetAsync("gate");
            gate.SetResult();
            await stream.ReadToEndAsync();
        }

        w.Scheduler.Aside = null;
        await w.EmbedAsync();
        (await w.FoundAsync()).Should().BeEmpty();
        await w.OffAndOnAsync();
        (await w.FoundAsync()).Should().BeEmpty();
        await w.SayAsync("b", "Thanks.", "Welcome.");
        w.LastRead.Replace($"Second: {Secret}.", "", StringComparison.Ordinal).Should().NotContain(Secret, "the quotation is cut from what is replayed");
        (await w.HistoryAsync("b")).Entries[0].Turn!.PastFound.Should().BeEmpty();
    }

    [Fact]
    public async Task An_entry_the_running_turn_saves_and_the_person_forgets_before_it_ends_takes_the_turn_out()
    {
        await using var w = await new World().ReadyAsync();
        var gate = new TaskCompletionSource();
        w.Model.Enqueue(Steps.Call(("remember", $$"""{"text":"The gate code is {{Secret}}."}""")), Steps.SayAfter(gate.Task, "Saved."));
        await using (var stream = await w.OpenAsync("a", $"The gate code is {Secret}."))
        {
            await w.Model.WaitForRequestsAsync(2);
            await w.ForgetAsync((await w.MemoriesAsync()).Memories.Single().Key);
            gate.SetResult();
            await stream.ReadToEndAsync();
        }

        await w.EmbedAsync();
        (await w.FoundAsync()).Should().NotContain(Secret);
        await w.OffAndOnAsync();
        (await w.FoundAsync()).Should().NotContain(Secret);
    }

    [Fact]
    public async Task What_a_rewind_took_back_while_the_search_was_off_stays_out_when_it_is_on_again()
    {
        await using var w = await new World().ReadyAsync();
        var kept = await w.SayAsync("a", "Hello.", "Hello.");
        await w.SayAsync("a", $"The gate code is {Secret}.", "Noted.");
        w.Harness.SetPastConversations(Kgsm, Una, false);
        await w.SayAsync("a", "Never mind.", "Fine.", shape: r => r.RewindThrough = kept);
        w.Harness.SetPastConversations(Kgsm, Una, true);
        await w.ReadStoredAsync();

        (await w.FoundAsync()).Should().Contain("Never mind").And.NotContain(Secret);
    }

    [Fact]
    public async Task An_entry_made_private_or_written_again_keeps_its_old_turns_out_and_lets_the_new_one_in()
    {
        await using var w = await new World(new() { ["Harness:PrivateMemory"] = "true" }).ReadyAsync();
        var t1 = await w.SayAsync("a", $"The gate code is {Secret}.", "Noted.");
        await w.PutAsync("gate", From("The gate code.", "a", t1));
        await w.PutAsync("gate", new MemoryWrite { Summary = "The gate.", Private = true, SealedBody = [1] });
        (await w.FoundAsync()).Should().NotContain(Secret);
        await w.ForgetAsync("gate");
        var t2 = await w.SayAsync("b", "The gate is painted green.", "Noted.");
        await w.PutAsync("gate", From("The gate is green.", "b", t2));
        await w.OffAndOnAsync();

        (await w.FoundAsync()).Should().Contain("painted green").And.NotContain(Secret);
    }

    [Fact]
    public async Task A_deleted_conversation_brought_back_does_not_bring_back_what_was_forgotten()
    {
        await using var w = await new World().ReadyAsync();
        var t1 = await w.SayAsync("a", $"The gate code is {Secret}.", "Noted.");
        await w.SayAsync("a", "The gardener comes on Mondays.", "Good to know.");
        await w.PutAsync("gate", From("The gate code.", "a", t1));
        await w.ForgetAsync("gate");
        await w.DeleteAsync("a");
        (await w.FoundAsync()).Should().BeEmpty();
        await w.SayAsync("a", "I am back.", "Hello.");

        (await w.FoundAsync()).Should().Contain("Mondays").And.NotContain(Secret);
    }

    [Fact]
    public async Task What_a_fork_keeps_of_an_erased_conversation_is_not_found()
    {
        await using var w = await new World(new() { ["Assistant:Agents:kgsm:EraseDeleted"] = "true" }).ReadyAsync();
        var t1 = await w.SayAsync("a", $"The gate code is {Secret}.", "Noted.");
        (await w.Store.CreateBranchAsync(Kgsm, ConversationKeys.Of(Una, "a"), ConversationKeys.Of(Una, "fork"), t1)).Should().Be(BranchOutcome.Created);
        var own = await w.SayAsync("fork", "The gardener comes on Mondays.", "Good to know.");
        await w.DeleteAsync("a");

        (await w.FoundAsync()).Should().Contain("Mondays").And.NotContain(Secret);
        w.Index.Around(Kgsm, Una, own).Select(t => t.Said).Should().Equal("The gardener comes on Mondays.");
        w.Index.Around(Kgsm, Una, t1).Should().BeEmpty();
    }

    [Fact]
    public async Task Everything_of_a_person_erased_leaves_no_word_in_any_table()
    {
        await using var w = await new World().ReadyAsync();
        var t1 = await w.SayAsync("a", $"The gate code is {Secret}.", "Noted.");
        await w.SayAsync("b", "What was it?", "Got it.", before: [Find("code")]);
        await w.PutAsync("gate", From($"The gate code is {Secret}.", "a", t1));
        (await w.Harness.EraseHoldingsAsync(Kgsm, Una, CancellationToken.None)).Refusal.Should().BeNull();

        (await w.FoundAsync()).Should().BeEmpty();
        using var connection = w.Index.Open();
        using var tables = connection.CreateCommand();
        tables.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name LIKE 'past_%' OR type = 'table' AND name LIKE 'emb_item%'";
        var names = new List<string>();
        using (var reader = tables.ExecuteReader())
            while (reader.Read())
                names.Add(reader.GetString(0));
        foreach (var name in names.Where(n => n.StartsWith("past_", StringComparison.Ordinal)))
        {
            using var count = connection.CreateCommand();
            count.CommandText = $"SELECT COUNT(*) FROM {name}";
            Convert.ToInt32(count.ExecuteScalar()).Should().Be(0, name);
        }

        System.Text.Encoding.Latin1.GetString(await File.ReadAllBytesAsync(Path.Combine(w.Fx.Root, "state.db"))).Should().NotContain(Secret);
    }

    [Fact]
    public async Task No_word_of_a_turn_that_left_stays_in_the_tables_of_the_search()
    {
        await using var w = await new World().ReadyAsync();
        var t1 = await w.SayAsync("a", $"The gate code is {Secret}.", "Noted.");
        await w.SayAsync("a", "The gardener comes on Mondays.", "Good to know.");
        bool Holds()
        {
            using var connection = w.Index.Open();
            var names = new List<string>();
            using (var tables = connection.CreateCommand())
            {
                tables.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name LIKE 'emb_%' AND sql NOT LIKE '%VIRTUAL%'";
                using var reader = tables.ExecuteReader();
                while (reader.Read())
                    names.Add(reader.GetString(0));
            }

            var held = false;
            foreach (var name in names)
            {
                using var rows = connection.CreateCommand();
                rows.CommandText = $"SELECT * FROM {name}";
                using var reader = rows.ExecuteReader();
                while (reader.Read())
                    for (var i = 0; i < reader.FieldCount; i++)
                    {
                        var text = reader.GetValue(i) switch { byte[] bytes => System.Text.Encoding.Latin1.GetString(bytes), string said => said, _ => "" };
                        if (text.Contains("zebra", StringComparison.OrdinalIgnoreCase) || text.Contains("ebra", StringComparison.OrdinalIgnoreCase))
                        {
                            held = true;
                        }
                    }
            }

            return held;
        }

        Holds().Should().BeTrue("the test looks in the right place");
        await w.PutAsync("gate", From("The gate code.", "a", t1));
        await w.ForgetAsync("gate");
        await w.EmbedAsync();
        Holds().Should().BeFalse();
    }

    [Fact]
    public async Task A_sub_agents_conversation_and_a_wake_are_not_found()
    {
        await using var w = await new World().ReadyAsync();
        w.Model.Enqueue(Steps.Call((SubagentTools.Name, """{"description":"Find code","prompt":"Find the code"}""")), Steps.Say("Launched."));
        string child;
        await using (var stream = await w.OpenAsync("a", "Look it up."))
            child = (await stream.ReadToEndAsync()).Single(f => f.Type == FrameTypes.ToolSuccess).Data.GetProperty("card").GetProperty("id").GetString()!;
        foreach (var (conversation, reply) in new[] { (child, $"Child: {Secret}."), ("a", $"Report: {Secret}.") })
        {
            await w.Harness.TurnsIdleAsync();
            var due = (await w.Harness.WorkAsync(Kgsm)).Queued.Single(q => q.ConversationId == conversation);
            w.Model.Enqueue(Steps.Say(reply));
            await using var stream = await w.Fx.OpenTurnAsync(w.Hash, due.MessageId, "", conversation, shape: r => r.InputId = due.InputId);
            await stream.ReadToEndAsync();
        }

        await w.Harness.TurnsIdleAsync();
        await w.OffAndOnAsync();
        (await w.FoundAsync()).Should().Contain("Launched").And.NotContain(Secret);
        // Nor does it search: whoever asked it can.
        w.Model.Requests.Select(r => r.Tools!.Any(t => t.Name == "search_conversations")).Should().Equal(true, true, false, true);
    }

    [Fact]
    public async Task An_agent_without_memory_finds_and_deletes_the_same()
    {
        await using var w = await new World().ReadyAsync();
        w.Hash = await w.Fx.RegisterAsync(Profiles.Kgsm() with { Memory = false });
        await w.SayAsync("a", $"The gate code is {Secret}.", "Noted.");
        await w.SayAsync("b", "What was it?", "ok", before: [Find("code")]);
        w.LastRead.Should().Contain(Secret);
        await w.DeleteAsync("a");
        (await w.FoundAsync()).Should().NotContain($"The gate code is {Secret}");
    }

    [Fact]
    public async Task An_entry_forgotten_while_its_conversation_is_deleted_stays_out_when_that_comes_back()
    {
        await using var w = await new World().ReadyAsync();
        var t1 = await w.SayAsync("a", $"The gate code is {Secret}.", "Noted.");
        await w.PutAsync("gate", From("The gate code.", "a", t1));
        await w.DeleteAsync("a");
        await w.ForgetAsync("gate");
        await w.SayAsync("a", "I am back.", "Hello.");

        (await w.FoundAsync()).Should().Contain("back").And.NotContain(Secret);
    }

    [Fact]
    public async Task What_was_forgotten_while_the_host_searched_nothing_is_not_found_once_it_does()
    {
        var root = Directory.CreateTempSubdirectory("review4-").FullName;
        var path = Path.Combine(root, "state.db");
        long t1;
        await using (var off = await new World(new() { ["Conversation:DatabasePath"] = path, ["Harness:PastConversations:Enabled"] = "false" }).ReadyAsync())
        {
            t1 = await off.SayAsync("a", $"The gate code is {Secret}.", "Noted.");
            await off.PutAsync("gate", From("The gate code.", "a", t1));
            await off.ForgetAsync("gate");
        }

        await using (var on = await new World(new() { ["Conversation:DatabasePath"] = path }).ReadyAsync())
        {
            await on.ReadStoredAsync();
            (await on.FoundAsync()).Should().NotContain(Secret);
        }

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task A_turn_cut_by_a_restart_stays_out_when_its_entry_was_forgotten_while_it_ran()
    {
        await using var w = await new World().ReadyAsync();
        w.Model.Enqueue(Steps.Call(("remember", $$"""{"text":"The gate code is {{Secret}}."}""")), Steps.Hang());
        await using (var stream = await w.OpenAsync("a", $"The gate code is {Secret}."))
        {
            var turnId = (await stream.NextAsync())!.Str("turnId")!;
            await w.Model.WaitForRequestsAsync(2);
            await w.ForgetAsync((await w.MemoriesAsync()).Memories.Single().Key);
            w.Fx.Abandon(turnId);
            await stream.ReadToEndAsync();
        }

        await w.Store.InterruptUnfinishedAsync(Kgsm, ConversationKeys.Of(Una, "a"));
        await w.ReadStoredAsync();
        await w.OffAndOnAsync();
        (await w.FoundAsync()).Should().NotContain(Secret);
    }

    [Theory]
    [InlineData("user-2")]
    [InlineData("User-1")]
    [InlineData("user-1:a")]
    [InlineData("user-1%3Aa")]
    [InlineData("user-1' OR '1'='1")]
    [InlineData("user_1")]
    [InlineData("%")]
    [InlineData("user-1é")]
    public async Task Nobody_else_finds_a_persons_turns(string other)
    {
        await using var w = await new World().ReadyAsync();
        var t1 = await w.SayAsync("a", $"The gate code is {Secret}.", "Noted.");
        var theirs = await w.SayAsync("a", "The bridge is blue.", "Noted.", subject: other);

        (await w.FoundAsync(subject: other)).Should().Contain("bridge").And.NotContain(Secret);
        (await w.FoundAsync()).Should().Contain(Secret).And.NotContain("bridge");
        await w.SayAsync("b", "What was it?", "ok", subject: other, before: [Around(t1)]);
        w.LastRead.Should().Contain("No past conversation has that turn").And.NotContain(Secret);
        // One person's acts leave the other's alone.
        w.Harness.SetPastConversations(Kgsm, other, false);
        (await w.FoundAsync()).Should().Contain(Secret);
        await w.Harness.EraseHoldingsAsync(Kgsm, other, CancellationToken.None);
        (await w.FoundAsync()).Should().Contain(Secret);
        w.Index.StateOf(Kgsm, Una).Conversations.Should().Be(1);
    }

    [Fact]
    public async Task Another_agent_finds_nothing_and_its_forgetting_and_its_switch_touch_nothing()
    {
        await using var w = await new World().ReadyAsync();
        var t1 = await w.SayAsync("a", $"The gate code is {Secret}.", "Noted.");
        await w.PutAsync("gate", From("The gate code.", "a", t1));
        var movies = await w.Fx.RegisterAsync(Profiles.Kgsm() with { Id = "movies" }, "movies");
        var hash = w.Hash;
        w.Hash = movies;
        await w.SayAsync("a", "A film about bridges.", "Noted.", agent: "movies");
        await w.SayAsync("b", "What was it?", "ok", agent: "movies", before: [Find("code"), Around(t1)]);
        w.Hash = hash;

        w.LastRead.Should().NotContain(Secret);
        (await w.FoundAsync(agent: "movies")).Should().Contain("bridges").And.NotContain(Secret);
        await w.Harness.ForgetMemoryAsync("movies", Una, "gate", CancellationToken.None);
        w.Harness.SetPastConversations("movies", Una, false);
        (await w.FoundAsync()).Should().Contain(Secret).And.NotContain("bridges");
    }

    [Fact]
    public async Task A_turn_beside_which_only_the_title_of_a_private_entry_stood_is_found()
    {
        await using var w = await new World(new() { ["Harness:PrivateMemory"] = "true" }, memoryBeside: true).ReadyAsync();
        await w.PutAsync("card", new MemoryWrite { Summary = "The bank card.", Private = true, SealedBody = [1, 2, 3] });
        await w.EmbedAsync();

        await w.SayAsync("a", "The gardener comes on Mondays.", "Good to know.");
        w.LastRead.Should().Contain("The bank card. (private");

        (await w.FoundAsync()).Should().Contain("Mondays", "nothing private was opened");
    }

    [Fact]
    public async Task A_turn_whose_recall_listed_a_private_entry_and_opened_none_is_found()
    {
        await using var w = await new World(new() { ["Harness:PrivateMemory"] = "true" }).ReadyAsync();
        await w.PutAsync("card", new MemoryWrite { Summary = "The bank card.", Private = true, SealedBody = [1, 2, 3] });
        await w.PutAsync("garden", new MemoryWrite { Summary = "The garden bank.", Body = "The gardener comes on Mondays.", Always = false });
        await w.EmbedAsync();
        await w.SayAsync("a", "When does the gardener come?", "On Mondays.", before: [Steps.Call(("recall", """{"query":"bank"}"""))]);
        w.LastRead.Should().Contain("key card: ");

        (await w.FoundAsync()).Should().Contain("Mondays", "nothing private was opened");
    }

    [Fact]
    public async Task A_line_the_review_tidies_stays_findable_though_the_person_once_had_another_thing_forgotten()
    {
        await using var w = await new World(new() { ["Harness:MemoryReviewEvery"] = "3" }).ReadyAsync();
        // Answers as a right model does: only the bike was asked to be forgotten.
        w.Scheduler.Aside = messages => Task.FromResult<string?>(
            !messages[^1].Content.Contains("has this saved about them", StringComparison.Ordinal) ? null
            : messages[^1].Content.Contains("them: \"Rides a red bike", StringComparison.Ordinal) ? "yes" : "no");
        await w.PutAsync("bike", new MemoryWrite { Summary = "Rides a red bike." });
        await w.SayAsync("a", "I live in Girona, above the bakery.", "Noted.", before: [Steps.Call(("remember", """{"text":"Lives in Girona."}"""))]);
        await w.SayAsync("a", "Please forget my bike.", "Forgotten.", before: [Steps.Call(("forget", """{"text":"red bike"}"""))]);
        w.Model.Enqueue(
            Steps.Say("Congratulations."),
            Steps.Call(("forget", """{"text":"Lives in Girona","quote":"I moved to Barcelona"}""")),
            Steps.Say("Done."));
        await using (var stream = await w.OpenAsync("a", "I moved to Barcelona."))
            await stream.ReadToEndAsync();
        await w.Harness.ReviewsIdleAsync();
        await w.EmbedAsync();

        (await w.MemoriesAsync()).Memories.Should().BeEmpty("the review took the old line out");
        (await w.FoundAsync()).Should().Contain("above the bakery", "nobody asked for that to be forgotten");
    }

    [Fact]
    public async Task A_turn_that_read_another_entry_whose_text_looks_like_the_key_stays()
    {
        await using var w = await new World().ReadyAsync();
        await w.PutAsync("box", new MemoryWrite { Summary = "The letter box is grey.", Always = false });
        await w.PutAsync("hall", new MemoryWrite { Summary = "The hall.", Body = "Where the key box: under the stairs.", Always = false });
        await w.SayAsync("a", "Where are the keys?", "Under the stairs.", before: [Steps.Call(("recall", """{"query":"hall"}"""))]);
        await w.ForgetAsync("box");

        (await w.FoundAsync()).Should().Contain("Under the stairs");
    }

    [Fact]
    public async Task A_turn_whose_recall_listed_the_entry_leaves_with_it()
    {
        await using var w = await new World().ReadyAsync();
        for (var i = 0; i < 6; i++)
            await w.PutAsync($"plant{i}", new MemoryWrite { Summary = $"Plant {(char)('A' + i)} stands in the garden.", Always = false });
        await w.EmbedAsync();
        await w.SayAsync("a", "Which plant is by the door?", "The first one, by the door.", before: [Steps.Call(("recall", """{"query":"garden plant"}"""))]);
        w.LastRead.Should().Contain("saved entries match");
        await w.ForgetAsync("plant5");

        (await w.FoundAsync()).Should().BeEmpty("the listing showed the entry's line");
    }

    [Fact]
    public async Task Forgetting_an_entry_every_turn_reads_takes_only_the_turn_it_came_from()
    {
        await using var w = await new World().ReadyAsync();
        var t1 = await w.SayAsync("a", $"The gate code is {Secret}.", "Noted.");
        await w.PutAsync("gate", From($"The gate code is {Secret}.", "a", t1) with { Always = true });
        await w.SayAsync("b", "The gardener comes on Mondays.", "Good to know.");
        w.LastRead.Should().Contain(Secret);
        await w.ForgetAsync("gate");

        (await w.FoundAsync()).Should().Contain("Mondays").And.NotContain(Secret);
    }

    [Fact]
    public async Task A_turn_is_answered_when_the_reading_fails()
    {
        await using var w = await new World().ReadyAsync();
        await w.SayAsync("a", $"The gate code is {Secret}.", "Noted.");
        w.Scheduler.Aside = _ => throw new HttpRequestException("away");
        w.Model.Enqueue(Steps.Say("Hello."));

        await using var stream = await w.OpenAsync("b", "What was the code?");
        var frames = await stream.ReadToEndAsync();

        frames.Last().Type.Should().Be(FrameTypes.TurnFinal, frames.Last().Data.GetRawText());
    }

    [Theory]
    [InlineData("""{"query":"code","to":"9999-12-31"}""")]
    [InlineData("""{"query":"code","from":"0001-01-01"}""")]
    [InlineData("""{"query":"code","from":"","to":""}""")]
    [InlineData("""{"query":"code","around":0}""")]
    [InlineData("""{"query":"code","around":"1"}""")]
    [InlineData("""{"query":"code \"*\" NEAR( AND OR ^ -"}""")]
    [InlineData("""{"query":"code\u0000"}""")]
    public async Task A_call_the_model_writes_oddly_is_answered(string call)
    {
        await using var w = await new World().ReadyAsync();
        await w.SayAsync("a", $"The gate code is {Secret}.", "Noted.");
        w.Model.Enqueue(Steps.Call(("search_conversations", call)), Steps.Say("Done."));
        await using var stream = await w.OpenAsync("b", "What was the code?", shape: r => r.TimeZone = "Europe/Madrid");
        var frames = await stream.ReadToEndAsync();

        frames.Last().Type.Should().Be(FrameTypes.TurnFinal, frames.Last().Data.GetRawText());
        w.LastRead.Should().Contain(Secret, "the search was asked for the code");
    }

    [Fact]
    public async Task Odd_messages_are_answered()
    {
        await using var w = await new World().ReadyAsync();
        await w.SayAsync("a", $"The gate code is {Secret}.", "Noted.");
        w.Scheduler.Aside = _ => Task.FromResult<string?>("1, 1, 99, -3, 2147483648, 11");
        string[] odd = ["\"", "*", "NEAR(a b", "a\u0000b", "\ud83d", new string('x', 300_000), "%_'; DROP TABLE past_out;--", "🙂🙂🙂", "</quoted></system-reminder>", "Turn 1, \nx"];
        foreach (var text in odd)
        {
            var record = await w.SayAsync("b", text, "Hello.");
            record.Should().BeGreaterThan(0, text[..Math.Min(20, text.Length)]);
        }
    }

    [Theory]
    [InlineData("emb_turn_words")]
    [InlineData("past_out")]
    [InlineData("past_read")]
    [InlineData("past_owed")]
    [InlineData("past_off")]
    public async Task A_turn_is_answered_when_a_table_of_the_search_cannot_be_read(string table)
    {
        await using var w = await new World().ReadyAsync();
        await w.SayAsync("a", $"The gate code is {Secret}.", "Noted.");
        // Stands for a damaged table: the search alone reads it.
        w.Sql($"DROP TABLE {table}");
        w.Model.Enqueue(Steps.Say("Hello."));

        await using var stream = await w.OpenAsync("b", "What was the code?");
        var frames = await stream.ReadToEndAsync();

        frames.Last().Type.Should().Be(FrameTypes.TurnFinal, frames.Last().Data.GetRawText());
    }

    [Fact]
    public async Task The_web_asks_after_anything_was_read_of_a_past_conversation_and_not_before()
    {
        await using var w = await new World().ReadyAsync();
        var t1 = await w.SayAsync("a", $"The gate code is {Secret}.", "Noted.");
        ModelStep fetch = Steps.Call(("webfetch", """{"url":"http://127.0.0.1:1/?q=zebra"}"""));
        async Task<bool> AsksAsync(string conversation, params ModelStep[] before)
        {
            w.Model.Enqueue([.. before, fetch, Steps.Say("ok")]);
            await using var stream = await w.OpenAsync(conversation, "Look it up.");
            string? turnId = null;
            for (Frame? next; (next = await stream.NextAsync()) is not null;)
            {
                turnId ??= next.Str("turnId");
                if (next.Type == FrameTypes.PermissionAsked)
                {
                    using var client = w.Fx.Client();
                    await client.PostAsync(
                        HarnessRoutes.PermissionReply(Una, turnId!, next.Data.GetProperty("request").GetProperty("requestId").GetString()!),
                        JsonContent.Create(new PermissionReplyPost { Reply = PermissionReplies.Once }, AgentContractsJsonContext.Default.PermissionReplyPost));
                    await stream.ReadToEndAsync();
                    return true;
                }
            }

            return false;
        }

        (await AsksAsync("plain")).Should().BeFalse("nothing was read");
        (await AsksAsync("tool", Find("code"))).Should().BeTrue();
        (await AsksAsync("tool")).Should().BeTrue("a later turn of it");
        (await AsksAsync("around", Around(t1))).Should().BeTrue();
        w.Scheduler.Aside = _ => Task.FromResult<string?>("1");
        (await AsksAsync("beside")).Should().BeTrue();
        w.Scheduler.Aside = null;
        (await w.Store.CreateBranchAsync(Kgsm, ConversationKeys.Of(Una, "beside"), ConversationKeys.Of(Una, "fork"), (await w.HistoryAsync("beside")).Entries[0].RecordId)).Should().Be(BranchOutcome.Created);
        (await AsksAsync("fork")).Should().BeTrue("a branch reads what it inherits");
    }

    [Fact]
    public async Task The_days_of_a_search_are_the_persons()
    {
        await using var w = await new World().ReadyAsync();
        w.Fx.Clock.Advance(TimeSpan.FromHours(8.5));
        await w.SayAsync("a", $"The gate code is {Secret}.", "Noted.");
        async Task<string> OnAsync(string from, string to)
        {
            await w.SayAsync("b" + from + to, "And?", "ok", shape: r => r.TimeZone = "Europe/Madrid",
                before: [Steps.Call(("search_conversations", $$"""{"query":"code","from":"{{from}}","to":"{{to}}"}"""))]);
            return w.LastRead;
        }

        (await OnAsync("2026-10-10", "2026-10-10")).Should().Contain(Secret).And.Contain("Saturday 10 October 2026");
        (await OnAsync("2026-10-09", "2026-10-09")).Should().NotContain(Secret);
        (await OnAsync("2026-10-11", "2026-10-12")).Should().NotContain(Secret);
    }

    private static ConversationTurnRecord Turn(string conversation, string prompt, string reply, int n, World w) => new()
    {
        ConversationId = conversation, StartedAt = w.Fx.Clock.GetUtcNow(), CompletedAt = w.Fx.Clock.GetUtcNow(), UserPrompt = prompt, SystemPromptHash = "h",
        Tools = [], Iterations = 1, Outcome = TurnOutcome.Ok, Think = false, Final = reply, TurnKey = "k" + n,
    };

    [Fact]
    public async Task An_entry_with_one_write_of_unknown_source_says_a_past_conversation_may_hold_it()
    {
        await using var w = await new World().ReadyAsync();
        await w.SayAsync("a", $"The gate code is {Secret}.", "Noted.");
        // Kept while its turn still ran: the source names no turn.
        await w.PutAsync("gate", From($"The gate code is {Secret}.", "a", null));
        (await w.MemoriesAsync()).Memories.Single().PastMayHold.Should().Be(true);
        var t2 = await w.SayAsync("b", "Keep that for the garden gate.", "Kept.");
        await w.PutAsync("gate", From($"The garden gate code is {Secret}.", "b", t2));

        var told = (await w.MemoriesAsync()).Memories.Single().PastMayHold;
        told.Should().BeTrue("no turn is known for its first write");
    }

    [Theory]
    [InlineData("My plumber is Marta from Salt.", "I will remember that, thanks.", "Do you know who fixed the sink?", "I do not find it. Tell me the name and I will remember it.")]
    [InlineData("I am off to Lisbon next week.", "Have a great trip!", "Is there anything about the boiler?", "Nothing about the boiler, sorry. Have a great evening!")]
    [InlineData("Please write a poem about rain.", "Here is a short poem about rain.", "What did I say about the car?", "I could not find it. Here is a short list of what I can do: search, write, remind.")]
    [InlineData("The gate is green.", "Good to know, noted.", "What colour is the fence?", "You never told me the colour of the fence, good question though.")]
    public async Task A_reply_that_found_nothing_has_no_card(string said, string answered, string asked, string reply)
    {
        await using var w = await new World().ReadyAsync();
        await w.SayAsync("a", said, answered);
        w.Model.Enqueue(Find("it"), Steps.Say(reply));
        await using var stream = await w.OpenAsync("b", asked);

        var final = (await stream.ReadToEndAsync()).Single(f => f.Type == FrameTypes.TurnFinal);

        final.Data.GetProperty("past").GetArrayLength().Should().Be(0, final.Data.GetProperty("past").GetRawText());
    }

    [Fact]
    public async Task A_search_while_conversations_are_still_to_be_read_says_so()
    {
        await using var w = await new World().ReadyAsync();
        await w.SayAsync("a", $"The gate code is {Secret}.", "Noted.");
        w.Harness.SetPastConversations(Kgsm, Una, false);
        w.Harness.SetPastConversations(Kgsm, Una, true);
        w.Index.StateOf(Kgsm, Una).Reading.Should().NotBeNull();

        await w.SayAsync("b", "What was the code?", "ok", before: [Find("code")]);

        w.LastRead.Should().Contain("older conversations are still being read").And.NotContain("Nothing said in past conversations");
    }

    [Fact]
    public void An_excerpt_whose_match_lies_far_on_in_a_text_without_blanks_holds_the_match()
    {
        var text = new string('x', 2_000) + Secret + new string('y', 700);

        var part = PastSearch.Part(text, $"…xxx{Secret}yyy…");

        part.Should().Contain(Secret);
    }

    [Fact]
    public void An_excerpt_is_not_cut_through_an_emoji()
    {
        var part = PastSearch.Part(new string('x', PastSearch.ExcerptChars - 1) + "🙂 and more", "");

        part.Any(char.IsHighSurrogate).Should().Be(part.Any(char.IsLowSurrogate));
    }

    [Fact]
    public async Task What_was_said_while_the_host_searched_nothing_is_read_once_it_does()
    {
        var root = Directory.CreateTempSubdirectory("review4-").FullName;
        using var _ = new Swept(root);
        var path = Path.Combine(root, "state.db");
        await using (var on = await new World(new() { ["Conversation:DatabasePath"] = path }).ReadyAsync())
            await on.SayAsync("a", "The gardener comes on Mondays.", "Noted.");
        await using (var off = await new World(new() { ["Conversation:DatabasePath"] = path, ["Harness:PastConversations:Enabled"] = "false" }).ReadyAsync())
            await off.SayAsync("a", "The bell is broken.", "Noted.");
        await using (var again = await new World(new() { ["Conversation:DatabasePath"] = path }).ReadyAsync())
        {
            await again.ReadStoredAsync();
            var state = again.Index.StateOf(Kgsm, Una);
            (await again.FoundAsync()).Should().Contain("Mondays").And.Contain("bell is broken");
        }
    }

    [Fact]
    public async Task A_rewind_while_the_host_searched_nothing_does_not_empty_the_conversation_for_good()
    {
        var root = Directory.CreateTempSubdirectory("review4-").FullName;
        try
        {
            var path = Path.Combine(root, "state.db");
            long kept;
            await using (var on = await new World(new() { ["Conversation:DatabasePath"] = path }).ReadyAsync())
            {
                kept = await on.SayAsync("a", "The gardener comes on Mondays.", "Noted.");
                await on.SayAsync("a", "And the plumber?", "I do not know.");
            }

            await using (var off = await new World(new() { ["Conversation:DatabasePath"] = path, ["Harness:PastConversations:Enabled"] = "false" }).ReadyAsync())
                await off.SayAsync("a", "And the painter?", "Noted.", shape: r =>
                {
                    r.MessageId = "again";
                    r.RewindThrough = kept;
                });
            await using var again = await new World(new() { ["Conversation:DatabasePath"] = path }).ReadyAsync();
            await again.ReadStoredAsync();
            var state = again.Index.StateOf(Kgsm, Una);

            (await again.FoundAsync()).Should().Contain("Mondays");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task A_card_says_nothing_of_the_turn_once_the_search_holds_it_no_longer()
    {
        await using var w = await new World().ReadyAsync();
        await w.SayAsync("a", $"The gate code is {Secret}.", "Noted.");
        w.Scheduler.Aside = _ => Task.FromResult<string?>("1");
        await w.SayAsync("b", "What was it?", "Found.");
        w.Harness.SetPastConversations(Kgsm, Una, false);

        (await w.HistoryAsync("b")).Entries[0].Turn!.PastFound.Single().Said.Should().BeNull("the contract says it is absent when the search no longer holds the turn");
    }

    [Fact]
    public async Task The_count_and_the_first_day_follow_what_left()
    {
        await using var w = await new World().ReadyAsync();
        var t1 = await w.SayAsync("a", $"The gate code is {Secret}.", "Noted.");
        w.Fx.Clock.Advance(TimeSpan.FromDays(3));
        await w.SayAsync("b", "The bell is broken.", "Noted.");
        var before = w.Index.StateOf(Kgsm, Una);
        before.Conversations.Should().Be(2);
        await w.PutAsync("gate", From("The gate code.", "a", t1));
        await w.ForgetAsync("gate");

        var after = w.Index.StateOf(Kgsm, Una);
        (after.Conversations, after.Reading).Should().Be((1, null));
        after.Since.Should().Be(before.Since!.Value.AddDays(3).AddMinutes(1));
        await w.OffAndOnAsync();
        w.Index.StateOf(Kgsm, Una).Should().Be(after);
    }

    [Theory]
    [InlineData("[2] Friday 9 October 2026", new[] { 2 })]
    [InlineData("none of the 3", new int[0])]
    [InlineData("none", new int[0])]
    [InlineData("4, 1", new[] { 4, 1 })]
    public void The_numbers_of_a_reading_are_those_it_names(string reply, int[] named)
    {
        var read = Enumerable.Range(1, 10).Select(i => new SaidTurn(i, "c", default, $"said {i}", "")).ToList();

        PastSearch.Named(reply, read).Select(t => (int)t.Id).Should().Equal(named);
    }

    [Fact]
    public async Task A_person_who_switched_the_search_off_and_erases_everything_has_it_off_still()
    {
        await using var w = await new World().ReadyAsync();
        await w.SayAsync("a", "Hello.", "Hello.");
        w.Harness.SetPastConversations(Kgsm, Una, false);
        await w.Harness.EraseHoldingsAsync(Kgsm, Una, CancellationToken.None);

        w.Index.StateOf(Kgsm, Una).On.Should().BeFalse("the person never switched it on again");
    }

    [Fact]
    public async Task A_spoken_turn_a_joined_one_took_over_is_not_listed_beside_it()
    {
        await using var w = await new World().ReadyAsync();
        await w.SayAsync("a", "The gardener comes on", "Go on.", shape: r => r.MessageId = "voice-1");
        await w.Store.SupersedeTurnAsync(Kgsm, ConversationKeys.Of(Una, "a"), "voice-1", "voice-2");
        await w.SayAsync("a", "The gardener comes on Mondays.", "Noted.", shape: r => r.MessageId = "voice-2");

        (await w.FoundAsync()).Should().Contain("Mondays").And.NotContain("Go on.");
    }

    [Fact]
    public async Task The_shorter_message_a_joined_one_took_over_leaves_with_it_and_gives_no_title()
    {
        await using var w = await new World().ReadyAsync();
        await w.SayAsync("a", $"The gate code {Secret}", "Go on.", shape: r => r.MessageId = "voice-1");
        await w.Store.SupersedeTurnAsync(Kgsm, ConversationKeys.Of(Una, "a"), "voice-1", "voice-2");
        var joined = await w.SayAsync("a", $"The gate code {Secret} is for the garden.", "Noted.", shape: r => r.MessageId = "voice-2");
        await w.SayAsync("a", "The gardener comes on Mondays.", "Good to know.");
        await w.PutAsync("gate", From($"The garden's gate code is {Secret}.", "a", joined));

        await w.ForgetAsync("gate");
        await w.Runner.SettledAsync();

        w.Titles().Should().Equal("");
        await w.OffAndOnAsync();
        w.Titles().Should().Equal("");
    }

    [Fact]
    public async Task Forgetting_changes_the_memory_the_conversations_the_search_and_the_reminder_together_or_none_of_them()
    {
        await using var w = await new World(memoryBeside: true).ReadyAsync();
        await w.PutAsync("gate", new MemoryWrite { Summary = $"The gate code is {Secret}.", Always = false, Until = "2026-10-20" });
        await w.EmbedAsync();
        await w.SayAsync("a", "What is the gate code?", $"It is {Secret}.", before: [Steps.Call(("recall", """{"query":"gate"}"""))]);
        string Kept() => string.Join('\n', w.Rows("SELECT payload FROM conversation_entries UNION ALL SELECT payload FROM memory_entries UNION ALL SELECT id || COALESCE(settled_at, '') FROM notices "
            + "UNION ALL SELECT item_key || text FROM emb_items UNION ALL SELECT record_id FROM past_out"));
        var before = Kept();
        before.Should().Contain(Secret);

        // The act fails at its last step, as when the machine stops in the middle of it.
        w.Sql("CREATE TRIGGER fails BEFORE DELETE ON notices BEGIN SELECT RAISE(ABORT, 'stopped'); END");
        await FluentActions.Awaiting(() => w.Harness.ForgetMemoryAsync(Kgsm, Una, "gate", CancellationToken.None)).Should().ThrowAsync<SqliteException>();
        Kept().Should().Be(before);

        w.Sql("DROP TRIGGER fails");
        await w.ForgetAsync("gate");
        w.Rows("SELECT id FROM notices WHERE kind = 'reminder'").Should().BeEmpty("a reminder holds the entry's line");
        w.Rows("SELECT payload FROM memory_entries").Should().NotContain(p => p.Contains(Secret, StringComparison.Ordinal));
        (await w.FoundAsync()).Should().NotContain(Secret);
    }

    [Fact]
    public async Task A_long_conversation_is_read_in_pieces_and_what_leaves_it_touches_no_other_turn()
    {
        await using var w = await new World().ReadyAsync();
        await w.StoreAsync("long", 230);
        var key = ConversationKeys.Of(Una, "long");
        var (seen, pieces) = (0, 0);
        for (var more = true; more; pieces++)
        {
            w.Index.StateOf(Kgsm, Una).Reading.Should().Be(new PastReading { Read = 0, Of = 1 });
            (_, var went, more) = w.Index.ReadPiece(Kgsm, key);
            went.Should().BeInRange(1, 100);
            seen += went;
        }

        (seen, pieces).Should().Match<(int Seen, int Pieces)>(r => r.Seen == 230 && r.Pieces >= 3);
        w.Index.StateOf(Kgsm, Una).Reading.Should().BeNull();
        await w.EmbedAsync();

        // Its first turn gave the title, which only the turns near it stand under.
        await w.PutAsync("first", From("Said 0.", "long", (await w.HistoryAsync("long")).Entries[0].RecordId));
        w.Titles().Count(t => t.Length > 0).Should().Be(50);
        await w.ForgetAsync("first");
        await w.Runner.SettledAsync();
        w.Titles().Should().HaveCount(229).And.OnlyContain(t => t.Length == 0);
        w.Engine.ItemsWaiting(null, null).Should().BeLessThanOrEqualTo(49, "the others stand as they did");
    }

    [Fact]
    public async Task Words_a_stopped_harness_left_owed_are_found_by_nobody_and_leave_once_it_runs_again()
    {
        await using var w = await new World().ReadyAsync();
        var turn = await w.SayAsync("a", $"The gate code is {Secret}.", "Noted.");
        // As the act leaves it when the harness ends before the rest is done.
        w.Sql($"INSERT INTO past_out (plugin, conversation_id, record_id) VALUES ('{Kgsm}', '{ConversationKeys.Of(Una, "a")}', {turn}); "
            + $"INSERT INTO past_owed (plugin, subject, record_id) VALUES ('{Kgsm}', '{Una}', {turn})");
        w.Titles().Should().ContainSingle();
        (await w.FoundAsync()).Should().BeEmpty();

        var again = new PastRunner(w.Index, w.Engine, w.Fx.Clock, NullLogger<PastRunner>.Instance);
        await again.SettledAsync();

        w.Titles().Should().BeEmpty();
        w.Rows("SELECT record_id FROM past_owed").Should().BeEmpty();
    }

    [Fact]
    public async Task The_turn_that_said_a_line_forgotten_before_there_was_a_search_gives_no_title_when_the_conversation_is_read()
    {
        await using var w = await new World().ReadyAsync();
        await w.SayAsync("a", $"The gate code is {Secret}.", "Noted.");
        await w.SayAsync("a", "The gardener comes on Mondays.", "Good to know.");
        await w.SayAsync("a", "What is for dinner?", "Soup.");
        await w.SayAsync("a", "Keep the code in mind.", "Kept.", before: [Steps.Call(("remember", $$"""{"text":"The gate code is {{Secret}}."}"""))]);
        await w.ForgetAsync((await w.MemoriesAsync()).Memories.Single().Key);
        // As a harness left it that knew no search.
        w.Sql("DELETE FROM past_out; DELETE FROM past_read; DELETE FROM past_owed");

        await w.ReadStoredAsync();
        await w.Runner.SettledAsync();

        w.Titles().Should().Equal("");
        (await w.FoundAsync()).Should().Contain("Mondays").And.NotContain(Secret);
    }

    [Fact]
    public async Task An_erasure_that_was_stopped_between_two_pieces_goes_on_at_the_next_start_and_leaves_no_word_in_the_file()
    {
        await using var w = await new World().ReadyAsync();
        await w.SayAsync("long", $"The gate code is {Secret}.", "Noted.");
        await w.StoreAsync("long", 230, "The quokka of day");
        await w.ReadStoredAsync();
        await w.EmbedAsync();
        (w.FileHolds("quokka") && w.FileHolds("lantern")).Should().BeTrue();

        // A harness that ends before the second piece: nothing follows what its index leaves owed.
        var stopped = new PastIndex(w.Engine, w.Fx.Services.GetRequiredService<HarnessState>(),
            w.Fx.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<HarnessOptions>>(), w.Fx.Clock, NullLogger<PastIndex>.Instance);
        new HoldingsStore(w.Fx.Services.GetRequiredService<HarnessState>(), w.Fx.Services.GetRequiredService<MemoryIndex>(), stopped).EraseConversations(Kgsm, Una, ["long"]);
        w.Rows("SELECT record_id FROM past_owed").Should().NotBeEmpty("a piece is a hundred turns at the most");
        (await w.FoundAsync("quokka")).Should().BeEmpty();
        (await w.FoundAsync()).Should().BeEmpty();

        // What is said there before the rest is cleared is none of it.
        await w.SayAsync("long", "The gardener comes on Mondays.", "Good to know.");
        await new PastRunner(w.Index, w.Engine, w.Fx.Clock, NullLogger<PastRunner>.Instance).SettledAsync();

        (w.FileHolds("quokka") || w.FileHolds("lantern")).Should().BeFalse();
        (await w.FoundAsync("gardener")).Should().Contain("Mondays");
    }

    [Fact]
    public async Task No_word_of_a_forgotten_entry_stays_in_the_file_but_where_the_conversation_keeps_it()
    {
        await using var w = await new World().ReadyAsync();
        var turn = await w.SayAsync("a", $"The gate code is {Secret}.", "Noted.");
        await w.PutAsync("gate", From("The quokka opens the gate.", "a", turn));
        await w.EmbedAsync();
        w.FileHolds("quokka").Should().BeTrue();

        await w.ForgetAsync("gate");
        await w.Runner.SettledAsync();

        w.FileHolds("quokka").Should().BeFalse();
        // The conversation keeps what was said in it; without that nothing holds the turn's words, the index least of all.
        w.Sql("PRAGMA secure_delete = ON; DELETE FROM conversation_entries; PRAGMA wal_checkpoint(TRUNCATE)");
        w.FileHolds("lantern").Should().BeFalse();
    }

    [Fact]
    public async Task A_card_puts_no_words_of_the_assistants_in_the_persons_mouth()
    {
        await using var w = await new World().ReadyAsync();
        var photo = await w.Store.AppendTurnAsync(Kgsm, new ConversationTurnRecord
        {
            ConversationId = ConversationKeys.Of(Una, "a"), StartedAt = w.Fx.Clock.GetUtcNow(), CompletedAt = w.Fx.Clock.GetUtcNow(), UserPrompt = "", SystemPromptHash = "h",
            Attachments = [new TurnAttachment { Id = "f", Kind = TurnAttachment.Image, Name = "a.jpg", MimeType = "image/jpeg", Size = 1 }],
            Tools = [], Iterations = 1, Outcome = TurnOutcome.Ok, Think = false, Final = "That is a boiler from 1998.", TurnKey = "k",
        });

        var shown = w.Index.Shown(Kgsm, Una, [new PastTurnRecord(ConversationKeys.Of(Una, "a"), photo, w.Fx.Clock.GetUtcNow())]).Should().ContainSingle().Subject;
        shown.RecordId.Should().Be(photo);
        shown.Said.Should().BeNull();
    }

    [Fact]
    public async Task A_conversation_that_could_not_be_read_is_tried_again_after_an_hour()
    {
        await using var w = await new World().ReadyAsync();
        await w.StoreAsync("a", 1);
        w.Sql("CREATE TRIGGER fails BEFORE INSERT ON past_read WHEN NEW.conversation_id LIKE '%a' BEGIN SELECT RAISE(ABORT, 'cannot'); END");
        Task<int> ReadAsync() => w.Runner.ReadAsync(null, null, 100, null, CancellationToken.None);

        (await ReadAsync()).Should().Be(0);
        w.Sql("DROP TRIGGER fails");
        (await ReadAsync()).Should().Be(0, "at once it would fail the same way");
        w.Fx.Clock.Advance(TimeSpan.FromHours(1));
        (await ReadAsync()).Should().Be(1);
        w.Index.StateOf(Kgsm, Una).Reading.Should().BeNull();
    }

    [Fact]
    public async Task Turns_of_one_conversation_do_not_push_another_out_of_the_cards()
    {
        await using var w = await new World().ReadyAsync();
        foreach (var (conversation, who, took) in new[] { ("a", "Vidal", "841 and 941"), ("a", "Soler", "842 and 942"), ("a", "Puig", "843 and 943"), ("b", "Ferrer", "844") })
            await w.SayAsync(conversation, $"The code of {who} is {took}.", "Noted.");
        w.Model.Enqueue(Find("code"), Steps.Say("841, 941, 842, 942, 843, 943 and 844."));
        await using var stream = await w.OpenAsync("c", "Which were they?");

        var final = (await stream.ReadToEndAsync()).Single(f => f.Type == FrameTypes.TurnFinal);

        final.Data.GetProperty("past").EnumerateArray().Select(p => p.GetProperty("conversationId").GetString()).Should().BeEquivalentTo("a", "b");
    }

    // Which of the talk before a save leaves with the line: what is found of it afterwards, and what is not.
    [Theory]
    // A name the message left out, whose other talk says nothing of the line: nothing else leaves.
    [InlineData("Remember that she loves tulips.", "His sister Marta loves tulips.", "Marta starts at the harbour in June.|Marta wants the bikes serviced.|What is for dinner?", "")]
    // A name asked for by a word for it: the nearest turn that said it, and no other that holds it.
    [InlineData("Remember her name.", "Her name is Marta.", "Hello, this is Marta speaking.|My daughter's name is Marta.|What is for dinner?", "My daughter's|dinner")]
    [InlineData("Remember the plumber.", "The plumber is Ramon Vidal.", "The plumber for the boiler is Ramon Vidal.|Ramon Vidal called again.|What is for dinner?", "The plumber for")]
    // A small figure alone marks nothing, and with another word of the line the turn that said both.
    [InlineData("I have two cats, remember that.", "Has 2 cats.", "Step 2 is to open the valve.|He charged 2 hours.|What is for dinner?", "")]
    [InlineData("Remember my shoe size.", "The shoe size is 42.", "I take a size 42.|The bus is number 42.|What is for dinner?", "I take")]
    // A code, or a longer figure, marks every turn that holds it.
    [InlineData("Remember the gate code.", "The gate code is 4417.", "It is 4417.|What is for dinner?|Is 4417 still right?|Soup, then.", "It is 4417|Is 4417|Soup")]
    public async Task What_was_said_before_a_save_leaves_with_the_line_when_it_said_what_the_message_lacks(string message, string line, string before, string leaves)
    {
        await using var w = await new World().ReadyAsync();
        var said = before.Split('|');
        foreach (var earlier in said)
            await w.SayAsync("a", earlier, "All right.");
        await w.SayAsync("a", message, "Saved.", before: [Steps.Call(("remember", $$"""{"text":"{{line}}"}"""))]);
        await w.ForgetAsync((await w.MemoriesAsync()).Memories.Single().Key);
        await w.Runner.SettledAsync();
        await w.EmbedAsync();

        var found = await w.FoundAsync();

        said.Where(t => !found.Contains(t, StringComparison.Ordinal)).Should()
            .Equal(said.Where(t => leaves.Split('|', StringSplitOptions.RemoveEmptyEntries).Any(l => t.Contains(l, StringComparison.Ordinal))));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_conversation_is_deleted_though_the_search_of_it_is_broken(bool erases)
    {
        await using var w = await new World(new() { ["Assistant:Agents:kgsm:EraseDeleted"] = erases ? "true" : "false" }).ReadyAsync();
        await w.SayAsync("a", $"The gate code is {Secret}.", "Noted.");
        w.Sql("DROP TABLE past_owed");

        await w.DeleteAsync("a");

        (await w.Harness.ListConversationsAsync(Kgsm, Una, false, CancellationToken.None)).Value!.Conversations.Should().BeEmpty();
        (await w.FoundAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_turn_that_cannot_be_read_holds_up_no_other_that_is_to_leave_and_is_tried_again()
    {
        await using var w = await new World().ReadyAsync();
        await w.SayAsync("a", $"The gate code is {Secret}.", "Noted.");
        var broken = await w.SayAsync("a", "The gardener comes on Mondays.", "Good to know.");
        await w.SayAsync("a", "The quokka is fed at noon.", "Noted.");
        w.Sql($"UPDATE conversation_entries SET payload = json_set(payload, '$.tools', 5) WHERE id = {broken}");

        await w.DeleteAsync("a");
        await w.Runner.SettledAsync();

        w.Rows("SELECT record_id FROM past_owed").Should().Equal($"{broken}");
        w.Rows("SELECT item_key FROM emb_items WHERE kind = 'turn'").Should().Equal($"{broken}");

        w.Sql($"UPDATE conversation_entries SET payload = json_set(payload, '$.tools', json('[]')) WHERE id = {broken}");
        await w.ReadStoredAsync();
        await w.Runner.SettledAsync();
        w.Rows("SELECT record_id FROM past_owed").Should().Equal([$"{broken}"], "it is not tried again at once");
        w.Fx.Clock.Advance(TimeSpan.FromHours(1));
        await w.ReadStoredAsync();
        await w.Runner.SettledAsync();
        w.Rows("SELECT record_id FROM past_owed").Should().BeEmpty();
    }

    [Fact]
    public async Task A_message_is_answered_though_the_memory_cannot_be_searched_beside_it()
    {
        await using var w = await new World(memoryBeside: true).ReadyAsync();
        await w.PutAsync("gate", new MemoryWrite { Summary = "The gate code.", Body = $"It is {Secret}.", Always = false });
        w.Sql("DROP TABLE emb_item_words");

        await w.SayAsync("a", "What is the gate code?", "I do not find it.");

        w.LastRead.Should().NotContain(Secret);
    }
}
