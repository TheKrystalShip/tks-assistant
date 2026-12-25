using System.Runtime.CompilerServices;
using System.Text.Json;

using FluentAssertions;

using Microsoft.Extensions.Options;

using NSubstitute;

using TheKrystalShip.Llm.Agent;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Tests;

/// <summary>
/// OpenCode's todo list as the loop answers it, and Hermes's stop gates: when the model stops, an unfinished
/// todo list and then the plugin's verification hook may send it back, each a bounded number of times, with
/// the reply it stopped on kept as the fallback.
/// </summary>
public class StopGateTests
{
    private const string Conversation = "cli:gates";

    private static readonly LlmToolDefinition Start = LlmToolDefinition.FromSchema(
        new Tool("start_server"), "Starts a server.", """{"type":"object","properties":{"server":{"type":"string"}}}""")
        with { Kind = ToolKinds.Write };

    private static readonly LlmToolDefinition Status = LlmToolDefinition.FromSchema(
        new Tool("server_status"), "Reads a server.", """{"type":"object","properties":{"server":{"type":"string"}}}""")
        with { Kind = ToolKinds.Read };

    private readonly IToolDispatcher _dispatcher = Substitute.For<IToolDispatcher>();
    private readonly TestConversationStore _store = new();

    private LlmAgent CreateAgent(ScriptedClient client)
    {
        _dispatcher.ExecuteAsync(Arg.Any<LlmToolCall>(), Arg.Any<CancellationToken>()).Returns(new ToolOutput("Done."));
        return TestContext.RoomyAgent(TestScheduler.Over(client), _dispatcher, _store, Options.Create(new LlmAgentOptions()));
    }

    private static AgentTurn Turn(int? steps = null, string prompt = "do the thing") => new()
    {
        Plugin = "tests",
        ConversationId = Conversation,
        UserPrompt = prompt,
        SystemPrompt = "system",
        Tools = [Start, Status, TodoWriteTool.Definition],
        Steps = steps,
    };

    private static LlmStreamChunk[] CallRound(string name, string argumentsJson) =>
    [
        new(null, new[] { new LlmToolCall(new Tool(name), ToolArguments.Parse(argumentsJson)) }, false),
        new(null, null, true),
    ];

    private static LlmStreamChunk[] TextRound(string text) => [new(text, null, false), new(null, null, true)];

    private static LlmStreamChunk[] Todos(params (string Content, string Status)[] items) => CallRound(
        TodoWriteTool.Name,
        "{\"todos\":[" + string.Join(",", items.Select(i => $"{{\"content\":\"{i.Content}\",\"status\":\"{i.Status}\"}}")) + "]}");

    private static async Task<List<AgentEvent>> DrainAsync(IAsyncEnumerable<AgentEvent> events)
    {
        var collected = new List<AgentEvent>();
        await foreach (var ev in events)
            collected.Add(ev);
        return collected;
    }

    private static string LastUser(IReadOnlyList<LlmMessage> sent) => sent.Last(m => m.Role == LlmRole.User).Content;

    // ── todowrite ───────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Todowrite_IsAnsweredByTheLoop_WithOpenCodesSummaryAndTheListAsItsCard()
    {
        var client = new ScriptedClient(
            Todos(("Start Ketchup", "in_progress"), ("Read its status", "pending"), ("Old plan", "cancelled"), ("Look", "completed")),
            Todos(("Start Ketchup", "completed"), ("Read its status", "completed"), ("Old plan", "cancelled"), ("Look", "completed")),
            TextRound("Done."));

        var events = await DrainAsync(CreateAgent(client).RunStreamAsync(Turn()));

        var first = events.First(e => e.Kind == AgentEventKind.ToolResult);
        first.ToolSummary.Should().Be(
            "Todos updated: 1/4 completed, 1 in progress, 1 pending, 1 cancelled. In progress: \"Start Ketchup\"");
        first.ToolData!.Value.GetProperty("todos").GetArrayLength().Should().Be(4);
        first.ToolData!.Value.GetProperty("todos")[0].GetProperty("status").GetString().Should().Be("in_progress");
        await _dispatcher.DidNotReceive().ExecuteAsync(Arg.Any<LlmToolCall>(), Arg.Any<CancellationToken>());
        events.Last().Kind.Should().Be(AgentEventKind.Final);
        events.Last().Text.Should().Be("Done.");
    }

    [Fact]
    public async Task Todowrite_RefusesAListWithAnUnknownState_AgainstItsSchema()
    {
        var client = new ScriptedClient(Todos(("Start Ketchup", "doing")), TextRound("ok"));

        var events = await DrainAsync(CreateAgent(client).RunStreamAsync(Turn()));

        var result = events.Single(e => e.Kind == AgentEventKind.ToolResult);
        result.ToolIsError.Should().BeTrue();
        result.ToolSummary.Should().Contain("must be one of \"pending\", \"in_progress\", \"completed\", \"cancelled\"");
    }

    [Fact]
    public void AListWithAnItemMissingItsContent_IsNoList()
    {
        TodoWriteTool.Read(ToolArguments.Parse("""{"todos":[{"content":" ","status":"pending"}]}""")).Should().BeNull();
        TodoWriteTool.Read(ToolArguments.Parse("""{"todos":"none"}""")).Should().BeNull();
    }

    [Fact]
    public void AnEmptyList_ReadsAsCleared()
    {
        TodoWriteTool.Summarize([]).Should().Be("Todos cleared");
    }

    // ── the todo gate ───────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task AReplyWithItemsUnfinished_IsSentBack_UntilTheListIsDone()
    {
        var client = new ScriptedClient(
            Todos(("Start Ketchup", "in_progress"), ("Read its status", "pending")),
            TextRound("I will start it now."),
            CallRound("start_server", """{"server":"ketchup"}"""),
            Todos(("Start Ketchup", "completed"), ("Read its status", "completed")),
            TextRound("Ketchup is up."));

        var events = await DrainAsync(CreateAgent(client).RunStreamAsync(Turn()));

        var nudge = LastUser(client.Sent[2]);
        nudge.Should().StartWith("[System: Your todo list still has unfinished items.");
        nudge.Should().Contain("- Start Ketchup (in_progress)\n- Read its status (pending)");
        client.Sent[2][^2].Role.Should().Be(LlmRole.Assistant);
        client.Sent[2][^2].Content.Should().Be("I will start it now.", "the reply it stopped on stays in what the model reads");
        events.Last().Text.Should().Be("I will start it now.\n\nKetchup is up.", "the reply a gate sent back stays the start of the reply");
        _store.Turns.Single().Final.Should().Be("I will start it now.\n\nKetchup is up.");
        string.Concat(events.Where(e => e.Kind == AgentEventKind.Token).Select(e => e.Text))
            .Should().Be("I will start it now.\n\nKetchup is up.", "the stream shows what the record holds");

        // A surface is told the gate sent the reply back and over what, and the record keeps it in its place.
        var gated = events.Should().ContainSingle(e => e.Kind == AgentEventKind.Gated).Subject;
        (gated.Text, gated.Items).Should().BeEquivalentTo((TurnGates.Todo, new[] { "Start Ketchup", "Read its status" }));
        var gate = _store.Turns.Single().Gates.Should().ContainSingle().Subject;
        (gate.Gate, gate.After).Should().Be((TurnGates.Todo, 1));
        gate.Open.Should().Equal("Start Ketchup", "Read its status");
    }

    [Fact]
    public async Task AReplyThatHadFinishedItsItems_IsTheWholeReply_WhenTheModelMarksThemAndWritesNothingMore()
    {
        var client = new ScriptedClient(
            Todos(("Count the eggs", "pending")),
            TextRound("Friday takes 9 eggs."),
            Todos(("Count the eggs", "completed")),
            TextRound(""));

        var events = await DrainAsync(CreateAgent(client).RunStreamAsync(Turn()));

        client.Sent.Should().HaveCount(4, "a reply already stands, so an empty step is not asked to answer");
        client.Sent.SelectMany(s => s).Should().NotContain(m => m.Content.Contains(new LlmAgentOptions().EmptyAfterToolsNote));
        events.Last().Text.Should().Be("Friday takes 9 eggs.");
        _store.Turns.Single().Final.Should().Be("Friday takes 9 eggs.");
        string.Concat(events.Where(e => e.Kind == AgentEventKind.Token).Select(e => e.Text)).Trim().Should().Be("Friday takes 9 eggs.");
    }

    // ── how long the model may be silent ────────────────────────────────────────────────────────

    // Runs the turn and answers each request's silence, in seconds; null is the backend's own time.
    private async Task<IReadOnlyList<double?>> SilencesAsync(AgentTurn turn, params LlmStreamChunk[][] rounds)
    {
        var client = new ScriptedClient(rounds);
        await DrainAsync(CreateAgent(client).RunStreamAsync(turn));
        return [.. client.Asked.Select(o => o?.EmptyAfterSilence?.TotalSeconds)];
    }

    [Fact]
    public async Task OnceTheListIsMarkedAfterTheGate_SilenceIsARightEnd_AndIsWaitedForThreeSeconds() =>
        (await SilencesAsync(
            Turn(), Todos(("Count the eggs", "pending")), TextRound("Friday takes 9 eggs."), Todos(("Count the eggs", "completed")), TextRound("")))
            .Should().Equal(null, null, null, 3);

    [Fact]
    public async Task WithAnItemStillOpen_TheModelIsGivenTheFullTime() =>
        (await SilencesAsync(
            Turn(), Todos(("One", "pending"), ("Two", "pending")), TextRound("One."), Todos(("One", "completed"), ("Two", "in_progress")),
            TextRound("Two."), Todos(("One", "completed"), ("Two", "completed")), TextRound("")))
            .Should().Equal(null, null, null, null, null, 3);

    [Fact]
    public async Task WhenAnotherToolRanSinceTheGate_ItsResultIsToBeAnswered_AndTheModelIsGivenTheFullTime() =>
        (await SilencesAsync(
            Turn(), Todos(("Start Ketchup", "pending")), TextRound("I will start it."), CallRound("start_server", """{"server":"ketchup"}"""),
            Todos(("Start Ketchup", "completed")), TextRound("Ketchup is up.")))
            .Should().Equal(null, null, null, null, null);

    [Fact]
    public async Task AListFinishedWithNoGate_LeavesTheModelTheFullTime() =>
        (await SilencesAsync(Turn(), Todos(("Count the eggs", "pending")), Todos(("Count the eggs", "completed")), TextRound("9.")))
            .Should().Equal((double?)null, null, null);

    [Fact]
    public async Task AMessageThePersonSentAfterTheGate_IsToBeAnswered_AndTheModelIsGivenTheFullTime()
    {
        // Taken once the list's call has run, before the request that reads its result.
        var rounds = 0;
        var turn = Turn() with
        {
            Steers = (closing, _) => ValueTask.FromResult<IReadOnlyList<SteerInput>>(
                !closing && ++rounds == 4 ? [new SteerInput("s1", "and on Sunday?", null)] : []),
        };

        (await SilencesAsync(
            turn, Todos(("Count the eggs", "pending")), TextRound("Friday takes 9 eggs."), Todos(("Count the eggs", "completed")), TextRound("21.")))
            .Should().Equal(null, null, null, null);
    }

    [Fact]
    public async Task AMessageThePersonSentAsTheTurnWasEnding_IsToBeAnswered_ThoughAReplyStands()
    {
        var sent = false;
        var turn = Turn() with
        {
            Steers = (closing, _) =>
            {
                var late = closing && !sent;
                sent |= late;
                return ValueTask.FromResult<IReadOnlyList<SteerInput>>(late ? [new SteerInput("s1", "and on Sunday?", null)] : []);
            },
        };

        (await SilencesAsync(
            turn, Todos(("Count the eggs", "pending")), TextRound("Friday takes 9 eggs."), Todos(("Count the eggs", "completed")), TextRound(""),
            TextRound("21.")))
            .Should().Equal(null, null, null, 3, null);
    }

    [Fact]
    public async Task TheTodoGate_SendsTheTurnBackTwiceAtMost()
    {
        var client = new ScriptedClient(
            Todos(("Start Ketchup", "pending")),
            TextRound("first"),
            TextRound("second"),
            TextRound("third"));

        var events = await DrainAsync(CreateAgent(client).RunStreamAsync(Turn()));

        client.Sent.Should().HaveCount(4);
        events.Last().Text.Should().Be("first\n\nsecond\n\nthird");
    }

    [Fact]
    public async Task AListFromAnEarlierTurn_StillHoldsTheTurn()
    {
        var first = new ScriptedClient(Todos(("Read its status", "pending")), TextRound("later"), TextRound("later"), TextRound("later"));
        await DrainAsync(CreateAgent(first).RunStreamAsync(Turn()));

        var client = new ScriptedClient(TextRound("hello"), Todos(("Read its status", "cancelled")), TextRound("Cancelled it."));
        var events = await DrainAsync(CreateAgent(client).RunStreamAsync(Turn(prompt: "anything else?")));

        LastUser(client.Sent[1]).Should().Contain("- Read its status (pending)");
        events.Last().Text.Should().Be("hello\n\nCancelled it.");
    }

    [Fact]
    public async Task AFinishedList_LetsTheTurnEnd()
    {
        var client = new ScriptedClient(Todos(("Start Ketchup", "completed"), ("Old", "cancelled")), TextRound("Done."));

        var events = await DrainAsync(CreateAgent(client).RunStreamAsync(Turn()));

        client.Sent.Should().HaveCount(2);
        events.Last().Text.Should().Be("Done.");
    }

    // ── the fallback ────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task ATurnSentBackThatReachesItsStepLimit_EndsOnTheReplyItStoppedOn()
    {
        var client = new ScriptedClient(
            Todos(("Start Ketchup", "pending")),
            TextRound("I could not start it."),
            CallRound("server_status", """{"server":"ketchup"}"""));

        var events = await DrainAsync(CreateAgent(client).RunStreamAsync(Turn(steps: 4)));

        client.Sent.Should().HaveCount(3, "the closing request is not made");
        events.Last().Text.Should().Be("I could not start it.");
        events.Last().Limit.Should().Be(TurnLimits.Steps);
        _store.Turns.Single().Outcome.Should().Be(TurnOutcome.CapHit);
    }

    [Fact]
    public async Task ATurnSentBackThatWritesNothing_EndsOnTheReplyItStoppedOn()
    {
        var client = new ScriptedClient(Todos(("Start Ketchup", "pending")), TextRound("Blocked on a port."), TextRound(""));

        var events = await DrainAsync(CreateAgent(client).RunStreamAsync(Turn()));

        events.Last().Text.Should().Be("Blocked on a port.");
        _store.Turns.Single().Outcome.Should().Be(TurnOutcome.Ok);
    }

    // ── after compaction ────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task AListWhoseCallASummaryFolded_IsShownBesideTheMessage()
    {
        var first = new ScriptedClient(Todos(("Read its status", "pending"), ("Start it", "completed")), TextRound("x"), TextRound("x"), TextRound("x"));
        await DrainAsync(CreateAgent(first).RunStreamAsync(Turn()));
        await _store.AddCheckpointAsync("tests", Conversation, "## Objective\nKeep Ketchup up.");

        var client = new ScriptedClient(TextRound("ok"), TextRound("ok"), TextRound("ok"));
        await DrainAsync(CreateAgent(client).RunStreamAsync(Turn(prompt: "go on")));

        LastUser(client.Sent[0]).Should().EndWith(
            "go on\n\n[Your active task list was preserved across context compression]\n- [ ] 1. Read its status (pending)");
    }

    [Fact]
    public async Task AListWhoseCallIsReplayed_IsNotShownAgain()
    {
        var first = new ScriptedClient(Todos(("Read its status", "pending")), TextRound("x"), TextRound("x"), TextRound("x"));
        await DrainAsync(CreateAgent(first).RunStreamAsync(Turn()));

        var client = new ScriptedClient(TextRound("ok"), TextRound("ok"), TextRound("ok"));
        await DrainAsync(CreateAgent(client).RunStreamAsync(Turn(prompt: "go on")));

        client.Sent[0].Should().NotContain(m => m.Content.Contains(TodoWriteTool.SnapshotHeader));
    }

    private sealed class ScriptedClient(params LlmStreamChunk[][] rounds) : ILlmClient
    {
        private readonly Queue<LlmStreamChunk[]> _rounds = new(rounds);

        public List<List<LlmMessage>> Sent { get; } = [];

        /// <summary>What each request chose for itself, in order.</summary>
        public List<LlmRequestOptions?> Asked { get; } = [];

        public Task<Result<LlmResponse>> ChatAsync(
            IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlmToolDefinition>? tools = null,
            LlmRequestOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("This fake only streams.");

        public async IAsyncEnumerable<LlmStreamChunk> ChatStreamAsync(
            IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlmToolDefinition>? tools = null,
            LlmRequestOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Sent.Add([.. messages]);
            Asked.Add(options);
            await Task.Yield();
            foreach (var chunk in _rounds.Count > 0 ? _rounds.Dequeue() : [])
                yield return chunk;
        }
    }
}
