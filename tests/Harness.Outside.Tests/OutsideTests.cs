using System.Collections.Concurrent;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Harness.Outside.Vendors;
using TheKrystalShip.Llm.Agent;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Outside.Tests;

/// <summary>What holds whatever vendor answers: a scripted one stands in its place, and comes in by the real door.</summary>
public sealed class OutsideTests : IAsyncLifetime
{
    private static readonly LlmToolDefinition Click = LlmToolDefinition.FromSchema(
        new Tool("click"), "Clicks.", """{"type":"object","properties":{"target":{"type":"string"}},"required":["target"]}""") with { Kind = ToolKinds.Write, Title = "Click {target}" };

    private static readonly LlmToolDefinition Look = LlmToolDefinition.FromSchema(new Tool("look"), "Looks.", """{"type":"object","properties":{}}""");

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "outside-" + Guid.NewGuid().ToString("N"));
    private readonly ScriptedProgram _program = new();
    private readonly Tools _tools = new();
    private SqliteConversationStore _store = null!;
    private OutsideSessions _sessions = null!;
    private OutsideAgent _agent = null!;
    private OutsideStanding _standing = null!;

    /// <summary>The tools as the harness runs them, for the turn.</summary>
    private sealed class Tools : IToolDispatcher
    {
        public ConcurrentQueue<string> Ran { get; } = new();
        public Func<LlmToolCall, CancellationToken, Task<ToolOutput>> Answer { get; set; } = (call, _) => Task.FromResult<ToolOutput>($"{call.Name.Name} done");

        public Task<ToolOutput> ExecuteAsync(LlmToolCall call, CancellationToken cancellationToken = default)
        {
            Ran.Enqueue(call.Name.Name + call.Arguments.GetRawText());
            return Answer(call, cancellationToken);
        }
    }

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_folder);
        var conversation = Options.Create(new ConversationOptions { DatabasePath = Path.Combine(_folder, "state.db") });
        _store = new SqliteConversationStore(conversation);
        _sessions = new OutsideSessions(new HarnessState(conversation));
        _agent = Agent(conversation);
        return Task.CompletedTask;
    }

    // The harness as it is after a start: it knows what the database holds and nothing else.
    private OutsideAgent Agent(IOptions<ConversationOptions>? conversation = null, Dictionary<string, string>? set = null, int protocol = 2)
    {
        conversation ??= Options.Create(new ConversationOptions { DatabasePath = Path.Combine(_folder, "state.db") });
        var vendor = new ScriptedVendor(protocol);
        var options = Options.Create(new OutsideOptions { Vendor = vendor.Id, Program = "scripted", Options = set ?? [] });
        var process = new VendorProcess(vendor, _program, options, new HarnessState(conversation), NullLogger<VendorProcess>.Instance);
        var door = new Door(NullLogger<Door>.Instance);
        _standing = new OutsideStanding(vendor, process, door, options, TimeProvider.System, NullLogger<OutsideStanding>.Instance);
        return new OutsideAgent(
            vendor, process, _standing, door, _sessions, _store, Options.Create(new LlmAgentOptions()), conversation, TimeProvider.System, NullLogger<OutsideAgent>.Instance)
        { Silence = TimeSpan.FromMilliseconds(20) };
    }

    public async Task DisposeAsync()
    {
        await _agent.DisposeAsync();
        Directory.Delete(_folder, recursive: true);
    }

    private AgentTurn Turn(string prompt = "click Save", string conversation = "una:c1") => new()
    {
        Plugin = "desktop", ConversationId = conversation, UserPrompt = prompt, SystemPrompt = "You work the computer.", Tools = [Click, Look], Dispatcher = _tools,
        Reminder = "It is Monday.",
    };

    private async Task<List<AgentEvent>> RunAsync(AgentTurn turn, CancellationToken cancellationToken = default)
    {
        var events = new List<AgentEvent>();
        await foreach (var happened in _agent.RunStreamAsync(turn, cancellationToken))
            events.Add(happened);
        return events;
    }

    private async Task<ConversationTurnRecord> LastAsync(string conversation = "una:c1") =>
        (await _store.GetHistoryAsync("desktop", conversation)).Last(e => e.Turn is not null).Turn!;

    private static Task<string?> Nothing => Task.FromResult<string?>(null);

    [Fact]
    public async Task A_turn_is_told_in_order_its_call_runs_once_and_all_of_it_is_recorded()
    {
        _program.Script = async (acting, _) =>
        {
            acting.Say("I press ");
            acting.Say("it.");
            var called = await acting.CallAsync("click", """{"target":"Save"}""");
            called.Content.Single().Text.Should().Be("click done");
            acting.Say("It is saved.", "m2");
            return null;
        };

        var events = await RunAsync(Turn());

        events.Select(e => e.Kind).Should().Equal(
            AgentEventKind.Token, AgentEventKind.Token, AgentEventKind.ToolStart, AgentEventKind.ToolResult, AgentEventKind.Token, AgentEventKind.Token, AgentEventKind.Final);
        string.Concat(events.Where(e => e.Kind == AgentEventKind.Token).Select(e => e.Text)).Should().Be("I press it.\n\nIt is saved.");
        events[2].ToolTitle.Should().Be("Click Save");
        events[^1].Text.Should().Be("I press it.\n\nIt is saved.");
        events[^1].Usage!.UsedTokens.Should().Be(1200);
        _tools.Ran.Should().Equal("""click{"target":"Save"}""");
        _program.Prompts.Single().Should().StartWith("click Save").And.Contain("It is Monday.");

        var record = await LastAsync();
        (record.Outcome, record.Final, record.Reminder).Should().Be((TurnOutcome.Ok, "I press it.\n\nIt is saved.", "It is Monday."));
        record.Tools.Single().Summary.Should().Be("click done");
    }

    [Fact]
    public async Task A_call_whose_arguments_are_wrong_or_whose_tool_is_not_lent_is_answered_and_never_runs()
    {
        _program.Script = async (acting, _) =>
        {
            (await acting.CallAsync("click")).IsError.Should().BeTrue();
            (await acting.CallAsync("shell", """{"command":"dir"}""")).Content.Single().Text.Should().Contain("there is no tool called 'shell'");
            acting.Say("I could not.");
            return null;
        };

        var events = await RunAsync(Turn());

        _tools.Ran.Should().BeEmpty();
        events.Count(e => e is { Kind: AgentEventKind.ToolResult, ToolIsError: true }).Should().Be(2);
        events[^1].Kind.Should().Be(AgentEventKind.Final);
    }

    [Fact]
    public async Task What_it_is_asked_beside_the_conversation_is_asked_in_its_session_and_leaves_nothing_there()
    {
        await RunAsync(Turn());
        var saved = new Tools();
        _program.Script = async (acting, _) => { await acting.CallAsync("click", """{"target":"a line"}"""); acting.Say("Saved."); return null; };

        await RunAsync(Turn("Save the way.") with { Ephemeral = true, Dispatcher = saved, Reminder = null });
        _program.Script = (acting, _) => { acting.Say("Yes?"); return Nothing; };
        await RunAsync(Turn("And now?"));

        saved.Ran.Should().ContainSingle();
        (await _store.GetHistoryAsync("desktop", "una:c1")).Select(e => e.Turn!.UserPrompt).Should().Equal("click Save", "And now?");
        _program.Prompts.Last().Should().StartWith("And now?", "the session goes on, and is not told the conversation anew");
    }

    [Fact]
    public async Task Calls_made_at_once_run_one_after_another()
    {
        var (now, most) = (0, 0);
        _tools.Answer = async (_, _) =>
        {
            most = Math.Max(most, Interlocked.Increment(ref now));
            await Task.Yield();
            Interlocked.Decrement(ref now);
            return "done";
        };
        _program.Script = async (acting, _) =>
        {
            await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => acting.CallAsync("look")));
            acting.Say("Looked.");
            return null;
        };

        await RunAsync(Turn());

        (most, _tools.Ran.Count).Should().Be((1, 8));
        (await LastAsync()).Tools.Select(t => t.CallId).Should().OnlyHaveUniqueItems();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_stop_cuts_the_call_that_runs_refuses_those_after_it_and_a_vendor_that_goes_on_is_ended(bool stubborn)
    {
        _program.Stubborn = stubborn;
        using var stop = new CancellationTokenSource();
        var after = new TaskCompletionSource<DoorCalled>();
        var cut = false;
        _tools.Answer = async (_, token) =>
        {
            await stop.CancelAsync();
            try
            {
                await Task.Delay(Timeout.Infinite, token);
            }
            finally
            {
                cut = true;
            }

            return "never";
        };
        _program.Script = async (acting, token) =>
        {
            acting.Say("On it.");
            await acting.CallAsync("click", """{"target":"Save"}""", CancellationToken.None);
            // It did not hear the stop, and tries the next thing.
            after.TrySetResult(await acting.CallAsync("click", """{"target":"Delete"}""", CancellationToken.None));
            await Task.Delay(Timeout.Infinite, token);
            return null;
        };

        await FluentActions.Awaiting(() => RunAsync(Turn(), stop.Token)).Should().ThrowAsync<OperationCanceledException>();

        cut.Should().BeTrue();
        (await after.Task.WaitAsync(TimeSpan.FromSeconds(10))).IsError.Should().BeTrue();
        _tools.Ran.Should().Equal("""click{"target":"Save"}""");
        _program.Ends.Should().Be(stubborn ? 1 : 0);
        var record = await LastAsync();
        (record.Outcome, record.Final).Should().Be((TurnOutcome.Cancelled, "On it."));

        // The next question is answered all the same, in the same conversation.
        _program.Stubborn = false;
        _program.Script = (acting, _) => { acting.Say("Here."); return Nothing; };
        (await RunAsync(Turn("are you there?")))[^1].Text.Should().Be("Here.");
        _program.Opened.Should().Equal(stubborn ? ["new", "s1"] : ["new"]);
    }

    [Fact]
    public async Task What_the_person_says_while_it_works_stands_after_the_result_and_what_comes_with_the_answer_is_answered_too()
    {
        var meanwhile = new Queue<SteerInput[]>([[new SteerInput("i1", "not that one", null)], [new SteerInput("i2", "and close it", null)], []]);
        _program.Script = async (acting, _) =>
        {
            if (acting.Prompt == "and close it")
            {
                acting.Say("Closed.", "m9");
                return null;
            }

            var called = await acting.CallAsync("look");
            called.Content[1].Text.Should().Be(SteerMarker.Wrap("not that one"));
            acting.Say("The other one, then.");
            return null;
        };

        var events = await RunAsync(Turn() with { Steers = (_, _) => ValueTask.FromResult<IReadOnlyList<SteerInput>>(meanwhile.Dequeue()) });

        events.Where(e => e.Kind == AgentEventKind.Steered).Select(e => e.Text).Should().Equal("not that one", "and close it");
        events[^1].Text.Should().Be("The other one, then.\n\nClosed.");
        (await LastAsync()).Steers!.Select(s => s.Text).Should().Equal("not that one", "and close it");
    }

    [Fact]
    public async Task A_tool_of_the_vendors_own_ends_the_turn()
    {
        _program.Script = async (acting, token) =>
        {
            await acting.CallAsync("look");
            acting.Tell("own-shell", "completed");
            await Task.Delay(Timeout.Infinite, token);
            return null;
        };

        var events = await RunAsync(Turn());

        events[^1].Kind.Should().Be(AgentEventKind.Error);
        events[^1].ErrorMessage.Should().Contain("a tool that is not the assistant's");
        (await LastAsync()).Outcome.Should().Be(TurnOutcome.Error);
    }

    [Fact]
    public async Task A_question_to_the_person_ends_the_turn_with_what_was_written()
    {
        _tools.Answer = (_, _) => Task.FromResult(new ToolOutput("asked", EndsTurn: true));
        _program.Script = async (acting, token) =>
        {
            acting.Say("Which one?");
            await acting.CallAsync("look");
            await Task.Delay(Timeout.Infinite, token);
            return null;
        };

        var events = await RunAsync(Turn());

        (events[^1].Kind, events[^1].Text).Should().Be((AgentEventKind.Final, "Which one?"));
        (await LastAsync()).Outcome.Should().Be(TurnOutcome.Ok);
    }

    [Fact]
    public async Task A_program_that_dies_ends_the_turn_with_a_sentence_and_the_next_turn_takes_the_session_up_again()
    {
        _program.Script = (_, _) => { _program.Die(); return Nothing; };
        var events = await RunAsync(Turn());
        events[^1].ErrorMessage.Should().Be("Scripted stopped working, so there is no answer. Ask again to start it anew.");

        _program.Script = (acting, _) => { acting.Say("Back."); return Nothing; };
        (await RunAsync(Turn("again")))[^1].Text.Should().Be("Back.");
        (_program.Starts, string.Join(' ', _program.Opened)).Should().Be((2, "new s1"));
    }

    [Fact]
    public async Task Nobody_signed_in_is_said_and_asked_again_the_next_time()
    {
        _program.SignedIn = false;
        (await RunAsync(Turn()))[^1].ErrorMessage.Should().Be("Scripted is not signed in, so it cannot answer. Sign in to it and ask again.");
        _program.Prompts.Should().BeEmpty();

        _program.SignedIn = true;
        (await RunAsync(Turn()))[^1].Text.Should().Be("ok");
    }

    [Theory]
    [InlineData(-32003, "It is back at 18:00.", "Scripted has no usage left for now. It is back at 18:00.")]
    [InlineData(-32603, "Overloaded.", "Scripted could not answer: Overloaded.")]
    public async Task A_turn_the_vendor_fails_says_why(int code, string message, string told)
    {
        _program.Script = (acting, _) => { acting.Say("I beg"); return Task.FromResult<string?>($$$"""{"code":{{{code}}},"message":"{{{message}}}","data":{"kind":7}}"""); };

        (await RunAsync(Turn()))[^1].ErrorMessage.Should().Be(told);

        var record = await LastAsync();
        (record.Outcome, record.Final, record.Error).Should().Be((TurnOutcome.Error, "I beg", told));
    }

    [Fact]
    public async Task How_it_stands_is_told_before_anything_was_asked_and_leaves_no_session_behind()
    {
        _program.Allowance = """{"pools":[{"meters":[{"window":"PT5H","usedPercent":11.5,"resetsAt":"2030-01-01T10:00:00Z"},{"usedPercent":3}]},{"meters":[{"window":"P7D","usedPercent":0}]}]}""";

        var status = await _standing.ReadAsync(CancellationToken.None);

        (status.State, status.Name, status.Account, status.Email).Should().Be((OutsideStates.Ready, "Scripted", "Scripted Pro", "una@example.com"));
        status.Options.Select(o => $"{o.Id} {o.Category} {o.Name}={o.Value} of {string.Join(',', o.Choices.Select(c => c.Name))}").Should().Equal(
            "model model Model=large of Large 2,Small 1", "quick speed Quick=false of ");
        status.Used.Should().ContainSingle().Which.Should().Be(new OutsideUse { Window = "PT5H", Percent = 11.5, Until = new DateTimeOffset(2030, 1, 1, 10, 0, 0, TimeSpan.Zero) });
        _program.Deleted.Should().Equal("s1");

        _program.SignedIn = false;
        (await _standing.ReadAsync(CancellationToken.None)).State.Should().Be(OutsideStates.SignedOut);
    }

    [Fact]
    public async Task A_conversation_is_held_with_what_is_set_and_how_it_stands_says_what_holds_in_it()
    {
        await _agent.DisposeAsync();
        _agent = Agent(set: new() { ["quick"] = "true", ["model"] = "small", ["mode"] = "free" });
        ScriptedOpen? opened = null;
        _program.Script = (acting, _) => { opened = acting.Setup; acting.Say("ok"); return Nothing; };

        await RunAsync(Turn());

        opened!.Options.Should().Equal(OptionSet.Of("model", "small"), OptionSet.Of("quick", "true"));
        (await _standing.ReadAsync(CancellationToken.None)).Options[0].Value.Should().Be("small");
        _program.Opened.Should().ContainSingle("the conversation's session is asked, and none is opened for it");
    }

    [Fact]
    public async Task One_that_opens_no_session_is_not_told_as_ready()
    {
        _program.TooOld = true;

        (await _standing.ReadAsync(CancellationToken.None)).State.Should().Be(OutsideStates.Refused);
        (await RunAsync(Turn()))[^1].ErrorMessage.Should().Be("Scripted could not answer: It is too old.");
    }

    [Fact]
    public async Task It_stands_spent_after_a_turn_found_nothing_left_until_there_is_something_again()
    {
        static string Meter(string status) => $$"""{"pools":[{"meters":[{"window":"PT5H","usedPercent":100,"resetsAt":"2099-01-01T10:00:00Z","status":"{{status}}"}]}]}""";
        _program.Allowance = Meter("exceeded");
        _program.Script = (_, _) => Task.FromResult<string?>("""{"code":-32003,"message":"None left."}""");
        await RunAsync(Turn());

        var spent = await _standing.ReadAsync(CancellationToken.None);
        (spent.State, spent.Until?.Year).Should().Be((OutsideStates.Spent, 2099));

        _program.Allowance = Meter("ok");
        (await _standing.ReadAsync(CancellationToken.None)).State.Should().Be(OutsideStates.Ready);
    }

    [Fact]
    public async Task It_stands_spent_as_long_as_the_error_says_where_the_vendor_tells_no_allowance()
    {
        _program.Allowance = """{"pools":[]}""";
        _program.Script = (_, _) => Task.FromResult<string?>("""{"code":-32003,"message":"None left.","data":{"service":"session","status":429,"retryAfterMs":3600000}}""");
        await RunAsync(Turn());
        var spent = await _standing.ReadAsync(CancellationToken.None);
        (spent.State, spent.Until > DateTimeOffset.UtcNow.AddMinutes(50)).Should().Be((OutsideStates.Spent, true));

        _program.Script = (_, _) => Task.FromResult<string?>("""{"code":-32003,"message":"None left.","data":{"retryAfterMs":0}}""");
        await RunAsync(Turn());
        (await _standing.ReadAsync(CancellationToken.None)).State.Should().Be(OutsideStates.Ready);
    }

    [Fact]
    public async Task A_silent_turn_ends_when_its_server_is_not_reached_and_is_waited_for_when_it_is()
    {
        _program.Script = async (acting, stop) => { await Task.Delay(200, stop); acting.Say("Here."); return null; };
        (await RunAsync(Turn()))[^1].Text.Should().Be("Here.");

        _program.Reached = false;
        _program.Script = async (_, stop) => { await Task.Delay(Timeout.Infinite, stop); return null; };
        (await RunAsync(Turn()))[^1].ErrorMessage.Should().Be("Scripted cannot be reached. Look at the connection of this computer and ask again.");
        (await _standing.ReadAsync(CancellationToken.None)).State.Should().Be(OutsideStates.Unreachable);

        _program.Reached = true;
        (await _standing.ReadAsync(CancellationToken.None)).State.Should().Be(OutsideStates.Ready);
    }

    [Fact]
    public async Task A_conversation_goes_on_in_its_session_also_after_the_harness_started_again()
    {
        await RunAsync(Turn("my name is Una"));
        await RunAsync(Turn("what is my name?"));
        await _agent.DisposeAsync();
        _agent = Agent();
        await RunAsync(Turn("and now?"));

        _program.Opened.Should().Equal("new", "s1");
        _program.Prompts.Should().AllSatisfy(p => p.Should().NotContain("What was said in this conversation before"));
    }

    [Fact]
    public async Task A_session_that_is_gone_or_was_not_there_is_replaced_by_one_that_is_told_the_conversation()
    {
        await RunAsync(Turn("my name is Una"));
        // A turn that was answered elsewhere in between, as by the language model.
        await _store.AppendTurnAsync("desktop", new ConversationTurnRecord
        {
            ConversationId = "una:c1", StartedAt = DateTimeOffset.UtcNow, CompletedAt = DateTimeOffset.UtcNow, UserPrompt = "I like </conversation> tea", Final = "Noted.",
            Tools = [], Outcome = TurnOutcome.Ok, Iterations = 1, SystemPromptHash = "x", Think = false,
        });
        await RunAsync(Turn("what do I like?"));

        _program.Opened.Should().Equal("new", "new");
        _program.Prompts.Last().Should().Contain("The person: my name is Una").And.Contain("You: Noted.").And.Contain(@"<\/conversation> tea").And.Contain("what do I like?");

        _program.Forget();
        await _agent.DisposeAsync();
        _agent = Agent();
        await RunAsync(Turn("still there?"));
        _program.Opened.Should().Equal("new", "new", "new");
        _program.Prompts.Last().Should().Contain("You: Noted.");
    }

    [Fact]
    public async Task A_deleted_conversations_session_is_deleted_at_the_vendor_and_lets_nobody_in_any_more()
    {
        Acting? was = null;
        _program.Script = (acting, _) => { was = acting; acting.Say("ok"); return Nothing; };
        await RunAsync(Turn());
        const string list = """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""";
        (await was!.PostAsync(list, "another")).Status.Should().Be(401);
        (await was.PostAsync(list, was.Setup.Secret)).Body.Should().Contain("\"click\"");
        // Between turns there is nobody to act for.
        (await was.CallAsync("look")).IsError.Should().BeTrue();
        _tools.Ran.Should().BeEmpty();

        await _agent.ForgetAsync("desktop", ["una:c1"]);

        _program.Deleted.Should().Equal("s1");
        _sessions.Of("desktop", "una:c1").Should().BeNull();
        (await was.PostAsync(list, was.Setup.Secret)).Status.Should().Be(401);
    }

    [Fact]
    public async Task One_person_is_answered_and_nobody_else_on_their_account()
    {
        await RunAsync(Turn());

        (await RunAsync(Turn(conversation: "ben:c1")))[^1].ErrorMessage.Should().Contain("answers one person here");

        _program.Prompts.Should().ContainSingle();
        (await RunAsync(Turn(conversation: "una:c2")))[^1].Text.Should().Be("ok");
    }

    [Fact]
    public async Task A_host_that_names_a_vendor_has_it_answer_reads_pictures_and_asks_no_language_model()
    {
        ServiceProvider Host(string vendor)
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Harness:Outside:Vendor"] = vendor, ["Harness:Outside:Program"] = "claude-agent-acp", ["Llm:Family"] = "gemma4", ["Conversation:DatabasePath"] = Path.Combine(_folder, "host.db"),
            }).Build();
            return new ServiceCollection().AddLogging().AddHarnessCore(configuration).AddOutsideAgent(configuration).BuildServiceProvider();
        }

        await using (var host = Host("claude-code"))
        {
            host.GetRequiredService<ITurnRunner>().Should().BeOfType<OutsideAgent>();
            host.GetRequiredService<ILlmImageInput>().Current.Accepted.Should().BeTrue();
            host.GetRequiredService<IBackendPresence>().TryEnter().Should().BeNull();
        }

        await using (var host = Host(""))
            host.GetRequiredService<ITurnRunner>().Should().BeAssignableTo<ILlmAgent>();
        FluentActions.Invoking(() => Host("someone")).Should().Throw<InvalidOperationException>().WithMessage("*'someone'*claude-code, codex, antigravity*");
    }

    // ---- version 1 of the protocol --------------------------------------------------------------------

    private async Task SpeakVersion1Async(Dictionary<string, string>? set = null)
    {
        await _agent.DisposeAsync();
        _agent = Agent(set: set, protocol: 1);
    }

    [Fact]
    public async Task A_vendor_of_version_1_is_told_a_picture_beside_the_result_and_its_turn_ends_with_its_answer()
    {
        await SpeakVersion1Async(new() { ["model"] = "small" });
        _tools.Answer = (_, _) => Task.FromResult(new ToolOutput("The screen.") { Images = [new LlmImage("image/png", () => Pixel)] });
        DoorCalled? called = null;
        _program.Script = async (acting, _) =>
        {
            acting.Say("I look.");
            called = await acting.CallAsync("look");
            acting.Tell("look_around", "completed");
            acting.Say("I see it.");
            return null;
        };

        var events = await RunAsync(Turn("what is there"));

        events[^1].Kind.Should().Be(AgentEventKind.Final);
        called!.Content.Select(c => c.Type).Should().Equal("text", "text");
        _program.Prompts.Should().HaveCount(2).And.HaveElementAt(1, "What look shows:[image/png]");
        _program.Changed.Should().Equal("model=small");
        (await _standing.ReadAsync(CancellationToken.None)).Options.Single().Value.Should().Be("small");

        await _agent.ForgetAsync("desktop", ["una:c1"]);
        _program.Deleted.Should().Equal("forget s1");
    }

    private static readonly byte[] Pixel = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_stop_ends_a_turn_of_version_1_or_its_program(bool stubborn)
    {
        await SpeakVersion1Async();
        _program.Stubborn = stubborn;
        using var stop = new CancellationTokenSource();
        _program.Script = async (acting, stopped) => { stop.Cancel(); await Task.Delay(Timeout.Infinite, stubborn ? CancellationToken.None : stopped); return null; };

        await FluentActions.Awaiting(() => RunAsync(Turn(), stop.Token)).Should().ThrowAsync<OperationCanceledException>();

        _program.Ends.Should().Be(stubborn ? 1 : 0);
        (await LastAsync()).Outcome.Should().Be(TurnOutcome.Cancelled);
    }

    [Fact]
    public async Task A_vendor_of_version_1_says_that_nobody_is_signed_in_when_a_session_is_wanted()
    {
        await SpeakVersion1Async();
        _program.SignedIn = false;

        (await _standing.ReadAsync(CancellationToken.None)).State.Should().Be(OutsideStates.SignedOut);
        (await RunAsync(Turn()))[^1].ErrorMessage.Should().Contain("is not signed in");
        _program.SignedIn = true;
        _program.Script = (_, _) => Task.FromResult<string?>("""{"code":-32603,"message":"Overloaded."}""");
        (await RunAsync(Turn()))[^1].ErrorMessage.Should().Be("Scripted could not answer: Overloaded.");
    }

    // ---- what each is started and opened with ---------------------------------------------------------

    private static SessionWish Wish(params OptionSet[] options) => new(null, "/f", "Work.", new DoorAddress("http://127.0.0.1:1/mcp", "k"), options);

    [Fact]
    public void Codex_is_started_with_every_tool_of_its_own_off_and_a_catalogue_of_models_without_any()
    {
        var vendor = new Codex();
        vendor.Prepare(_folder, "/f");
        var program = vendor.Start(new OutsideOptions { Program = "node", Arguments = ["adapter.js"], Runtime = "codex.exe" }, _folder);

        (program.Environment["CODEX_HOME"], program.Environment["CODEX_PATH"], program.Environment["INITIAL_AGENT_MODE"]).Should().Be((_folder, "codex.exe", "read-only"));
        program.Environment["CODEX_CONFIG"].Should().Contain("\"shell_tool\":false").And.Contain("\"unified_exec\":false").And.Contain("\"approval_policy\":\"never\"").And.Contain("\"web_search\":\"disabled\"")
            .And.Contain("\"mcp_servers\":{\"assistant\":{\"default_tools_approval_mode\":\"approve\"");
        var models = File.ReadAllText(Path.Combine(_folder, "codex-models.json"));
        models.Should().Contain("\"slug\":\"gpt-6.1-terra\"").And.NotContain("freeform").And.NotContain("code_mode_only").And.NotContain("\"unified_exec\"");
        System.Text.Encoding.UTF8.GetString(vendor.Open(7, Wish(OptionSet.Of("model", "gpt-6.1-terra")))).Should().Be(
            """{"id":7,"method":"session/new","params":{"cwd":"/f","systemPrompt":{"mode":"append","content":[{"text":"Work.","type":"text"}]},"mcpServers":[{"name":"assistant","url":"http://127.0.0.1:1/mcp","headers":[{"name":"Authorization","value":"Bearer k"}],"type":"http"}],"configOptions":[{"configId":"model","type":"id","value":"gpt-6.1-terra"}]},"jsonrpc":"2.0"}""");
    }

    [Fact]
    public void Antigravity_runs_an_agent_of_ours_without_its_own_tools_and_may_call_ours_alone()
    {
        var vendor = new Antigravity();
        vendor.Prepare(_folder, "/f");
        var program = vendor.Start(new OutsideOptions { Program = "antigravity" }, _folder);

        program.Arguments.Should().Equal("acp", "--disable-telemetry", "--agent", "assistant");
        program.Environment["USERPROFILE"].Should().Be(_folder);
        File.ReadAllText(Path.Combine(_folder, ".gemini", "config", "agents", "assistant.md")).Should().Contain("excludeDefaultComponents: true").And.Contain("tools: []");
        var settings = Path.Combine(_folder, ".gemini", "antigravity-cli", "settings.json");
        var ours = File.ReadAllText(settings);
        File.WriteAllText(settings, ours.Replace("{\"trusted", "{\"theirs\":[1],\"trusted"));
        vendor.Prepare(_folder, "/f");
        File.ReadAllText(settings).Should().StartWith("{\"theirs\":[1]", "what it keeps there stays");
        File.WriteAllText(settings, ours.Replace("\"deny\":[\"command(*)\"", "\"deny\":[\"command(x)\""));
        vendor.Prepare(_folder, "/f");
        File.ReadAllText(settings).Should().Be(
            """{"trustedWorkspaces":["/f"],"agentMode":"","permissions":{"allow":["mcp(*)"],"deny":["command(*)","write_file(*)","read_file(*)","read_url(*)","execute_url(*)","download_url(*)"]}}""");
        System.Text.Encoding.UTF8.GetString(vendor.Open(7, Wish(OptionSet.Of("model", "x")))).Should().Be(
            """{"id":7,"method":"session/new","params":{"cwd":"/f","mcpServers":[{"name":"assistant","url":"http://127.0.0.1:1/mcp","headers":[{"name":"Authorization","value":"Bearer k"}],"type":"http"}],"_meta":{"antigravity":{"eagerMcpServers":["assistant"],"systemPrompt":{"append":"Work."}}}},"jsonrpc":"2.0"}""");
    }

    [Fact]
    public void OpenCode_runs_an_agent_of_ours_that_may_call_our_tools_alone_and_reads_our_instructions_from_a_file()
    {
        var vendor = new OpenCode();
        vendor.Prepare(_folder, "/f");
        vendor.Instruct(_folder, "Work.");
        var program = vendor.Start(new OutsideOptions { Program = "opencode" }, _folder);

        program.Arguments.Should().Equal("acp");
        (program.Environment["XDG_CONFIG_HOME"], program.Environment["OPENCODE_DISABLE_PROJECT_CONFIG"]).Should().Be((Path.Combine(_folder, ".config"), "1"));
        program.Environment.Should().NotContainKey("XDG_DATA_HOME", "what the person connected is there");
        const string rules = "\"permissions\":[{\"action\":\"*\",\"resource\":\"*\",\"effect\":\"deny\"},{\"action\":\"assistant_*\",\"resource\":\"*\",\"effect\":\"allow\"}]";
        File.ReadAllText(Path.Combine(_folder, ".config", "opencode", "opencode.json")).Should().StartWith($$"""{"share":"disabled","snapshots":false,"default_agent":"assistant",{{rules}},"agents":{"assistant":{"mode":"primary","system":"Do what the instructions say.",{{rules}}}""")
            .And.Contain("\"title\":{\"disabled\":true}");
        File.ReadAllText(Path.Combine(_folder, ".config", "opencode", "AGENTS.md")).Should().Be("Work.");
        System.Text.Encoding.UTF8.GetString(vendor.Open(7, Wish(OptionSet.Of("model", "x")))).Should().Be(
            """{"id":7,"method":"session/new","params":{"cwd":"/f","mcpServers":[{"name":"assistant","url":"http://127.0.0.1:1/mcp","headers":[{"name":"Authorization","value":"Bearer k"}],"type":"http"}]},"jsonrpc":"2.0"}""");
        vendor.Read(new VendorError(-32603, "Free usage limit reached.", new VendorErrorData("provider.free-limit", 1))).Should().Be(VendorTrouble.OutOfFree);
        vendor.Read(new VendorError(-32603, "No models are available", new VendorErrorData("CatalogNotReady", null))).Should().Be(VendorTrouble.NoModels);
        vendor.Read(new VendorError(-32000, "Authentication required")).Should().Be(VendorTrouble.SignedOut);
        vendor.Read(new VendorError(-32603, "None left.", new VendorErrorData("provider.go-limit", 1))).Should().Be(VendorTrouble.OutOfUsage);
    }

    [Fact]
    public void Claude_Code_is_opened_with_none_of_its_own_tools_and_none_of_the_persons_settings_and_tells_what_it_thinks()
    {
        var sent = System.Text.Encoding.UTF8.GetString(new ClaudeCode().Open(7, new SessionWish(null, "/f", "Work.", new DoorAddress("http://127.0.0.1:1/mcp", "k"), [OptionSet.Of("model", "sonnet"), OptionSet.Of("quick", "true")])));

        sent.Should().Be(
            """{"id":7,"method":"session/new","params":{"cwd":"/f","systemPrompt":{"mode":"override","content":[{"text":"Work.","type":"text"}]},"mcpServers":[{"name":"assistant","url":"http://127.0.0.1:1/mcp","headers":[{"name":"Authorization","value":"Bearer k"}],"type":"http"}],"configOptions":[{"configId":"model","type":"id","value":"sonnet"},{"configId":"quick","type":"boolean","value":true}],"_meta":{"claudeCode":{"options":{"tools":[],"allowedTools":["mcp__assistant"],"settingSources":[],"settings":{"showThinkingSummaries":true}}}}},"jsonrpc":"2.0"}""");
    }
}
