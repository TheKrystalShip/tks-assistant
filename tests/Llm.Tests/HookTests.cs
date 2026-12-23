using System.Runtime.CompilerServices;

using FluentAssertions;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

using TheKrystalShip.Llm.Agent;
using TheKrystalShip.Llm.Hooks;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Tests;

/// <summary>The turn's hooks: what each point may do to a turn, in what order, how often, and what becomes of one that breaks.</summary>
public class HookTests
{
    private static readonly LlmToolDefinition Remove = LlmToolDefinition.FromSchema(
        new Tool("remove_server"), "Removes a server.", """{"type":"object","properties":{"server":{"type":"string"}}}""")
        with { Kind = ToolKinds.Write };

    private readonly Dispatcher _dispatcher = new();
    private readonly TestConversationStore _store = new();

    private async Task<(List<AgentEvent> Events, Client Client)> RunAsync(IReadOnlyList<ITurnHook> hooks, params LlmStreamChunk[][] rounds)
    {
        var client = new Client(rounds);
        var agent = TestContext.RoomyAgent(TestScheduler.Over(client), _dispatcher, _store, Options.Create(new LlmAgentOptions()));
        var events = new List<AgentEvent>();
        await foreach (var ev in agent.RunStreamAsync(new AgentTurn
        {
            Plugin = "tests", ConversationId = "cli:hooks", UserPrompt = "remove ketchup", SystemPrompt = "system", Tools = [Remove], Hooks = hooks,
        }))
            events.Add(ev);
        return (events, client);
    }

    private static LlmStreamChunk[] Call(params string[] servers) =>
    [
        new(null, servers.Select(s => new LlmToolCall(new Tool("remove_server"), ToolArguments.Parse($$"""{"server":"{{s}}"}"""))).ToArray(), false),
        new(null, null, true),
    ];

    private static LlmStreamChunk[] Say(string text) => [new(text, null, false), new(null, null, true)];

    private static List<string> Results(Client client, int request) =>
        [.. client.Sent[request].Where(m => m.Role == LlmRole.Tool).Select(m => m.Content)];

    [Fact]
    public async Task A_held_call_is_not_run_and_the_same_tool_runs_in_a_later_round()
    {
        var hook = new Hook("backup") { Before = _ => CallVerdict.Hold("Make a backup first.") };

        var (events, client) = await RunAsync([hook], Call("ketchup"), Call("ketchup"), Say("Removed."));

        Results(client, 1).Should().Equal(
            "Error: Nothing was done yet: remove_server was held back so that you read this first.\nMake a backup first.\n"
            + "If the call is still right, make it again and it runs.");
        _dispatcher.Ran.Should().Equal("ketchup");
        events[^1].Kind.Should().Be(AgentEventKind.Final);
        _store.Turns[^1].Hooks.Should().ContainSingle().Which.Should().Match<HookRun>(r =>
            r.Hook == "backup" && r.Point == "before-call" && r.Answer == "held" && r.Tool == "remove_server" && r.CallId == "tc_0");
    }

    [Fact]
    public async Task Every_call_of_the_round_a_tool_is_held_in_is_held()
    {
        var hook = new Hook("backup") { Before = _ => CallVerdict.Hold("Make a backup first.") };

        await RunAsync([hook], Call("ketchup", "mustard"), Say("Shall I?"));

        _dispatcher.Ran.Should().BeEmpty("neither call was made with the note read");
    }

    [Fact]
    public async Task A_refused_call_never_runs_and_the_first_hook_that_stops_it_answers()
    {
        var never = new Hook("never") { Before = _ => CallVerdict.Refuse("Servers are not removed here.") };
        var after = new Hook("after") { Before = _ => CallVerdict.Hold("Read this.") };

        var (_, client) = await RunAsync([never, after], Call("ketchup"), Call("ketchup"), Say("I can't."));

        Results(client, 2).Should().HaveCount(2).And.OnlyContain(r => r.StartsWith(
            "Error: Nothing was done: remove_server is not allowed here.\nServers are not removed here.\n", StringComparison.Ordinal));
        _dispatcher.Ran.Should().BeEmpty();
        after.Asked.Should().Be(0);
    }

    [Fact]
    public async Task Notes_stand_under_the_result_in_the_hooks_order_and_a_stopped_call_gets_none()
    {
        var one = new Hook("one") { After = _ => "Tell its players." };
        var two = new Hook("two") { After = _ => "It frees 4 GB." };

        var (_, client) = await RunAsync([one, two], Call("ketchup"), Say("Removed."));

        Results(client, 1).Should().Equal("Removed ketchup.\n\n[Note: Tell its players.]\n[Note: It frees 4 GB.]");
        _store.Turns[^1].Tools.Single().Summary.Should().Be("Removed ketchup.", "the record keeps the result as the tool gave it");
    }

    [Fact]
    public async Task A_reply_sent_on_stands_as_the_start_and_one_taken_back_is_gone()
    {
        var on = new Hook("on") { End = r => r.Text == "First." ? EndVerdict.Continue("Go on.", ["the rest"]) : null };
        var (events, client) = await RunAsync([on], Say("First."), Say("Second."));

        client.Sent[1][^1].Content.Should().Be("Go on.");
        events[^1].Text.Should().Be("First.\n\nSecond.");
        events.Should().ContainSingle(e => e.Kind == AgentEventKind.Gated && e.Text == "on" && e.Items!.Single() == "the rest");

        var back = new Hook("back") { End = r => r.Text == "Wrong." ? EndVerdict.Rewrite("Write it again.") : null };
        (events, _) = await RunAsync([back], Say("Wrong."), Say("Right."));

        events[^1].Text.Should().Be("Right.");
        events.Should().Contain(e => e.Kind == AgentEventKind.TextReset);
    }

    [Fact]
    public async Task A_hook_sends_a_turn_back_twice_and_all_of_them_together_four_times()
    {
        Hook Always(string name) => new(name) { End = _ => EndVerdict.Continue(name) };

        var (events, client) = await RunAsync(
            [Always("a"), Always("b"), Always("c")], Say("1"), Say("2"), Say("3"), Say("4"), Say("5"), Say("6"));

        client.Sent.Skip(1).Select(m => m[^1].Content).Should().Equal("a", "a", "b", "b");
        events[^1].Kind.Should().Be(AgentEventKind.Final);
    }

    [Fact]
    public async Task A_hook_that_breaks_before_a_call_keeps_it_from_running_and_stops_the_turn()
    {
        var hook = new Hook("rules") { Before = _ => throw new InvalidOperationException("rules.json is not readable") };

        var (events, client) = await RunAsync([hook], Call("ketchup"), Say("never asked"));

        _dispatcher.Ran.Should().BeEmpty();
        client.Sent.Should().ContainSingle("the model is asked nothing more");
        events.Single(e => e.Kind == AgentEventKind.ToolResult).ToolSummary.Should().Be("Error: " + HookText.NotRun);
        events[^1].Kind.Should().Be(AgentEventKind.Interrupted);
        events[^1].Hook.Should().Be(new HookFault("rules", "rules", HookPoint.BeforeCall, "rules.json is not readable", "remove_server"));
        var turn = _store.Turns[^1];
        turn.Outcome.Should().Be(TurnOutcome.Interrupted);
        turn.Hooks!.Single().Should().Match<HookRun>(r => r.Answer == "broke" && r.Reason == "rules.json is not readable");
    }

    [Fact]
    public async Task A_hook_that_breaks_after_a_call_leaves_its_result_and_stops_the_turn()
    {
        var hook = new Hook("format") { After = _ => throw new InvalidOperationException("no formatter") };

        var (events, client) = await RunAsync([hook], Call("ketchup"), Say("never asked"));

        _dispatcher.Ran.Should().Equal("ketchup");
        client.Sent.Should().ContainSingle();
        _store.Turns[^1].Tools.Single().Should().Match<RecordedToolCall>(c => c.Summary == "Removed ketchup." && !c.IsError);
        events[^1].Hook!.Point.Should().Be(HookPoint.AfterCall);
    }

    [Fact]
    public async Task A_hook_that_breaks_at_the_end_leaves_the_reply_and_says_it_is_not_checked()
    {
        var hook = new Hook("facts") { End = _ => throw new HookBrokeException("dates", "Dates", new FormatException("bad date")) };

        var (events, _) = await RunAsync([hook], Say("On the 31st of February."));

        _store.Turns[^1].Final.Should().Be("On the 31st of February.");
        events[^1].ErrorMessage.Should().Be("The hook \"Dates\" broke while it checked the answer, so the answer is not checked: bad date");
        events[^1].Hook!.Hook.Should().Be("dates", "the check that broke is named, not the hook that holds it");
    }

    [Fact]
    public async Task A_hook_past_its_time_is_broken_and_its_run_is_cancelled()
    {
        var clock = new FakeTimeProvider();
        var cancelled = new TaskCompletionSource();
        var slow = new Slow(cancelled);
        var runner = new HookRunner([slow], clock, NullLogger.Instance);

        var asked = runner.BeforeCallAsync(new HookCall(new LlmToolCall(new Tool("remove_server"), ToolArguments.Parse("{}")), null), 0, default);
        // The run and its limit both began before the call above returned, so the clock can move at once.
        clock.Advance(slow.Timeout);

        (await asked)!.Text.Should().Be(HookText.NotRun);
        runner.Fault!.Reason.Should().Be("it did not answer within 5 seconds.");
        await cancelled.Task;
    }

    [Fact]
    public async Task Stopping_the_turn_stops_the_hook_and_breaks_none()
    {
        var cancelled = new TaskCompletionSource();
        var runner = new HookRunner([new Slow(cancelled)], new FakeTimeProvider(), NullLogger.Instance);
        using var stop = new CancellationTokenSource();

        var asked = runner.BeforeCallAsync(new HookCall(new LlmToolCall(new Tool("remove_server"), ToolArguments.Parse("{}")), null), 0, stop.Token);
        await stop.CancelAsync();

        await FluentActions.Awaiting(() => asked).Should().ThrowAsync<OperationCanceledException>();
        await cancelled.Task;
        runner.Fault.Should().BeNull();
    }

    private sealed class Hook(string name) : ITurnHook
    {
        public string Name => name;

        public Func<HookCall, CallVerdict?>? Before { get; init; }

        public Func<HookResult, string?>? After { get; init; }

        public Func<HookReply, EndVerdict?>? End { get; init; }

        public int Asked { get; private set; }

        public bool Sees(HookPoint point, string? tool) => point switch
        {
            HookPoint.BeforeCall => Before is not null,
            HookPoint.AfterCall => After is not null,
            _ => End is not null,
        };

        public ValueTask<CallVerdict?> BeforeCallAsync(HookCall call, CancellationToken cancellationToken)
        {
            Asked++;
            return new(Before!(call));
        }

        public ValueTask<string?> AfterCallAsync(HookCall call, HookResult result, CancellationToken cancellationToken) => new(After!(result));

        public ValueTask<EndVerdict?> BeforeEndAsync(HookReply reply, CancellationToken cancellationToken) => new(End!(reply));
    }

    private sealed class Slow(TaskCompletionSource cancelled) : ITurnHook
    {
        public string Name => "slow";

        public TimeSpan Timeout => TimeSpan.FromSeconds(5);

        public bool Sees(HookPoint point, string? tool) => true;

        public async ValueTask<CallVerdict?> BeforeCallAsync(HookCall call, CancellationToken cancellationToken)
        {
            await using var _ = cancellationToken.Register(() => cancelled.TrySetResult());
            await cancelled.Task;
            return null;
        }
    }

    private sealed class Dispatcher : IToolDispatcher
    {
        public List<string> Ran { get; } = [];

        public Task<ToolOutput> ExecuteAsync(LlmToolCall call, CancellationToken cancellationToken = default)
        {
            var server = call.GetString("server")!;
            lock (Ran)
                Ran.Add(server);
            return Task.FromResult(new ToolOutput($"Removed {server}."));
        }
    }

    private sealed class Client(LlmStreamChunk[][] rounds) : ILlmClient
    {
        private readonly Queue<LlmStreamChunk[]> _rounds = new(rounds);

        public List<List<LlmMessage>> Sent { get; } = [];

        public Task<Result<LlmResponse>> ChatAsync(
            IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlmToolDefinition>? tools = null,
            LlmRequestOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("This fake only streams.");

        public async IAsyncEnumerable<LlmStreamChunk> ChatStreamAsync(
            IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlmToolDefinition>? tools = null,
            LlmRequestOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Sent.Add([.. messages]);
            await Task.Yield();
            foreach (var chunk in _rounds.Count > 0 ? _rounds.Dequeue() : [])
                yield return chunk;
        }
    }
}
