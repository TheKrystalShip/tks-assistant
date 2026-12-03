using System.Runtime.CompilerServices;
using System.Text.Json;

using FluentAssertions;

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

using NSubstitute;

using TheKrystalShip.Llm.Agent;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Tests;

/// <summary>
/// A turn that calls tools writes its steps as they complete, a turn the host abandoned stays unfinished, and
/// an unfinished turn continues from its steps: a call that has a result does not run again, a call without
/// one is reported to the model as cut off, and the next message of a conversation that holds one ends it as
/// interrupted. The store is the real one over a file, reopened where a test restarts the harness.
/// </summary>
public sealed class LlmAgentResumeTests : IDisposable
{
    private const string Conversation = "cli:resume";
    private const string Plugin = "tests";

    private static readonly LlmToolDefinition Status = LlmToolDefinition.FromSchema(
        new Tool("get_status"), "Reads a server's status.",
        """{"type":"object","properties":{"instance_name":{"type":"string"}},"required":["instance_name"]}""");

    private static readonly LlmToolDefinition Listing = LlmToolDefinition.FromSchema(
        new Tool("list_servers"), "Lists servers.", """{"type":"object"}""");

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"kgsm-resume-{Guid.NewGuid():N}.db");
    private readonly IToolDispatcher _dispatcher = Substitute.For<IToolDispatcher>();
    private readonly List<LlmToolCall> _dispatched = [];

    public void Dispose()
    {
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            try { File.Delete(_dbPath + suffix); } catch { /* best-effort temp cleanup */ }
    }

    private SqliteConversationStore Open() =>
        new(Options.Create(new ConversationOptions { DatabasePath = _dbPath }));

    private LlmAgent AgentOver(SqliteConversationStore store, ScriptedClient client)
    {
        _dispatcher.ExecuteAsync(Arg.Any<LlmToolCall>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                _dispatched.Add(call.Arg<LlmToolCall>());
                return new ToolOutput("running 27015");
            });
        return TestContext.RoomyAgent(TestScheduler.Over(client), _dispatcher, store, Options.Create(new LlmAgentOptions()));
    }

    private static AgentTurn Turn(string prompt = "how is terraria", UnfinishedTurn? resume = null, Func<bool>? abandoned = null) => new()
    {
        Plugin = Plugin,
        ConversationId = Conversation,
        UserPrompt = prompt,
        SystemPrompt = "system",
        Tools = [Status, Listing],
        Resume = resume,
        Abandoned = abandoned,
    };

    private static LlmToolCall Call(string id, string tool = "get_status") =>
        new(new Tool(tool), ToolArguments.Of(("instance_name", "terraria-1")), id);

    private static LlmStreamChunk[] CallRound(params LlmToolCall[] calls) =>
        [new(null, calls, false), new(null, null, true)];

    private static LlmStreamChunk[] TextRound(string text) => [new(text, null, false), new(null, null, true)];

    private static async Task<List<AgentEvent>> DrainAsync(IAsyncEnumerable<AgentEvent> events)
    {
        var collected = new List<AgentEvent>();
        await foreach (var ev in events)
            collected.Add(ev);
        return collected;
    }

    private static ConversationTurnRecord Head(string key, string prompt = "how is terraria") => new()
    {
        ConversationId = Conversation,
        StartedAt = DateTimeOffset.UtcNow,
        CompletedAt = DateTimeOffset.UtcNow,
        UserPrompt = prompt,
        SystemPromptHash = "h",
        Tools = [],
        Iterations = 0,
        Outcome = TurnOutcome.Unfinished,
        Think = false,
        TurnKey = key,
    };

    private static RecordedToolCall Recorded(string id, string summary, string tool = "get_status") =>
        new(new Tool(tool), ToolArguments.Of(("instance_name", "terraria-1")), summary, 3, CallId: id);

    /// <summary>The turn is cut after the stated parts were written: its head, then the rounds.</summary>
    private static async Task CutAsync(SqliteConversationStore store, string key, params (LlmToolCall[] Calls, RecordedToolCall[] Results)[] rounds)
    {
        await store.AppendTurnStartAsync(Plugin, Head(key));
        foreach (var (calls, results) in rounds)
        {
            await store.AppendTurnStepAsync(Plugin, new TurnStep(key, Conversation, DateTimeOffset.UtcNow, calls));
            foreach (var result in results)
                await store.AppendTurnResultAsync(Plugin, new TurnResult(key, Conversation, DateTimeOffset.UtcNow, result));
        }
    }

    private List<string> Kinds()
    {
        using var connection = new SqliteConnection($"Data Source={_dbPath}");
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT kind FROM conversation_entries WHERE conversation_id = $c ORDER BY id;";
        cmd.Parameters.AddWithValue("$c", Conversation);
        var kinds = new List<string>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            kinds.Add(reader.GetString(0));
        return kinds;
    }

    private static IEnumerable<LlmMessage> ToolMessages(IEnumerable<LlmMessage> sent) => sent.Where(m => m.Role == LlmRole.Tool);

    // ── steps as they complete ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task ATurnThatCallsTools_WritesItsHeadItsStepsAndItsResults_ThenEndsWithTheKey()
    {
        var store = Open();
        var client = new ScriptedClient(CallRound(Call("tc_0")), CallRound(Call("tc_1", "list_servers")), TextRound("It runs."));

        await DrainAsync(AgentOver(store, client).RunStreamAsync(Turn()));

        Kinds().Should().Equal("started", "step", "result", "step", "result", "turn");
        var history = await store.GetHistoryAsync(Plugin, Conversation);
        var turn = history.Should().ContainSingle().Which.Turn!;
        turn.Outcome.Should().Be(TurnOutcome.Ok);
        turn.Final.Should().Be("It runs.");
        turn.Tools.Select(t => t.CallId).Should().Equal("tc_0", "tc_1");
        turn.Iterations.Should().Be(3);
        turn.TurnKey.Should().NotBeNull();
    }

    [Fact]
    public async Task ATurnThatCallsNoTool_WritesOnlyItsRecord()
    {
        var store = Open();

        await DrainAsync(AgentOver(store, new ScriptedClient(TextRound("Hello."))).RunStreamAsync(Turn("hi")));

        Kinds().Should().Equal("turn");
        (await store.GetHistoryAsync(Plugin, Conversation)).Single().Turn!.TurnKey.Should().BeNull();
    }

    [Fact]
    public async Task ACallWithoutAResult_IsWhatTheStoreHoldsWhileTheCallRuns()
    {
        var store = Open();
        UnfinishedTurn? during = null;
        _dispatcher.ExecuteAsync(Arg.Any<LlmToolCall>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                during = store.GetUnfinishedAsync(Plugin, Conversation).GetAwaiter().GetResult();
                return new ToolOutput("running");
            });
        var agent = TestContext.RoomyAgent(
            TestScheduler.Over(new ScriptedClient(CallRound(Call("tc_0")), TextRound("ok"))), _dispatcher, store,
            Options.Create(new LlmAgentOptions()));

        await DrainAsync(agent.RunStreamAsync(Turn()));

        during.Should().NotBeNull();
        var round = during!.Rounds.Should().ContainSingle().Which;
        round.Calls.Select(c => c.Id).Should().Equal("tc_0");
        round.Results.Should().BeEmpty();
    }

    // ── the host abandons a turn ────────────────────────────────────────────────────────────────

    /// <summary>Runs a turn whose first call never answers until the run is cancelled; returns once it is waiting.</summary>
    private async Task<Task> RunCutAtTheCallAsync(SqliteConversationStore store, CancellationTokenSource cts, Func<bool>? abandoned)
    {
        var waiting = new TaskCompletionSource();
        _dispatcher.ExecuteAsync(Arg.Any<LlmToolCall>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                waiting.TrySetResult();
                await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());
                return new ToolOutput("never");
            });
        var agent = TestContext.RoomyAgent(
            TestScheduler.Over(new ScriptedClient(CallRound(Call("tc_0")))), _dispatcher, store,
            Options.Create(new LlmAgentOptions()));
        var run = Task.Run(async () =>
        {
            try
            {
                await DrainAsync(agent.RunStreamAsync(Turn(abandoned: abandoned), cts.Token));
            }
            catch (OperationCanceledException)
            {
            }
        });
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(30));
        return run;
    }

    [Fact]
    public async Task ATurnTheHostAbandonedAfterItsSteps_WritesNoEnd_AndStaysUnfinished()
    {
        var store = Open();
        using var cts = new CancellationTokenSource();
        var run = await RunCutAtTheCallAsync(store, cts, abandoned: () => true);

        await cts.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(30));

        Kinds().Should().Equal("started", "step");
        var unfinished = await store.GetUnfinishedAsync(Plugin, Conversation);
        unfinished!.Rounds.Single().Results.Should().BeEmpty();
        (await store.GetHistoryAsync(Plugin, Conversation)).Single().Turn!.Outcome.Should().Be(TurnOutcome.Unfinished);
    }

    [Fact]
    public async Task ATurnThePersonCancelled_EndsAsCancelled_WithTheStepsItWrote()
    {
        var store = Open();
        using var cts = new CancellationTokenSource();
        var run = await RunCutAtTheCallAsync(store, cts, abandoned: () => false);

        await cts.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(30));

        Kinds().Should().Equal("started", "step", "turn");
        var turn = (await store.GetHistoryAsync(Plugin, Conversation)).Single().Turn!;
        turn.Outcome.Should().Be(TurnOutcome.Cancelled);
        (await store.GetUnfinishedAsync(Plugin, Conversation)).Should().BeNull();
    }

    // ── resuming ────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task ATurnCutBetweenACallAndItsResult_ResumesWithTheCallReportedAsCutOff_AndRunsNothingAgain()
    {
        var store = Open();
        using var cts = new CancellationTokenSource();
        var run = await RunCutAtTheCallAsync(store, cts, abandoned: () => true);
        await cts.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(30));
        _dispatched.Clear();

        // The harness restarts: the store is opened again over the same file.
        var reopened = Open();
        var unfinished = (await reopened.GetUnfinishedAsync(Plugin, Conversation))!;
        var client = new ScriptedClient(TextRound("I could not tell whether it ran."));
        var events = await DrainAsync(AgentOver(reopened, client).RunStreamAsync(
            Turn(prompt: unfinished.Entry.Turn!.UserPrompt, resume: unfinished)));

        _dispatched.Should().BeEmpty();
        var sent = client.Sent.Single();
        sent.Where(m => m.Role == LlmRole.User).Select(m => m.Content).Should().Equal("how is terraria");
        sent.Single(m => m.ToolCalls is { Count: > 0 }).ToolCalls!.Single().Id.Should().Be("tc_0");
        ToolMessages(sent).Single().Content.Should().Be(new ConversationOptions().CutCallNote);
        events.Last().Kind.Should().Be(AgentEventKind.Final);

        var turn = (await reopened.GetHistoryAsync(Plugin, Conversation)).Should().ContainSingle().Which.Turn!;
        turn.Outcome.Should().Be(TurnOutcome.Ok);
        turn.Final.Should().Be("I could not tell whether it ran.");
        turn.Tools.Single().IsError.Should().BeTrue();
        turn.Tools.Single().Summary.Should().Be(new ConversationOptions().CutCallNote);
        turn.Iterations.Should().Be(2);
        turn.StartedAt.Should().Be(unfinished.Entry.Turn.StartedAt);
        (await reopened.GetUnfinishedAsync(Plugin, Conversation)).Should().BeNull();
        Kinds().Should().Equal("started", "step", "result", "turn");
    }

    [Fact]
    public async Task ATurnCutAfterAToolResult_ResumesWithTheResultInFrontOfTheModel_AndRunsNothingAgain()
    {
        var store = Open();
        await CutAsync(store, "u_1", ([Call("tc_0")], [Recorded("tc_0", "running 27015")]));
        var unfinished = (await store.GetUnfinishedAsync(Plugin, Conversation))!;
        var client = new ScriptedClient(TextRound("Terraria runs on 27015."));

        await DrainAsync(AgentOver(store, client).RunStreamAsync(Turn(resume: unfinished)));

        _dispatched.Should().BeEmpty();
        ToolMessages(client.Sent.Single()).Single().Content.Should().Be("running 27015");
        var turn = (await store.GetHistoryAsync(Plugin, Conversation)).Single().Turn!;
        turn.Outcome.Should().Be(TurnOutcome.Ok);
        turn.Tools.Select(t => t.CallId).Should().Equal("tc_0");
        turn.Tools[0].IsError.Should().BeFalse();
    }

    [Fact]
    public async Task ATurnCutAfterAModelResponse_ResumesWithEveryCallReportedAsCutOff()
    {
        var store = Open();
        await CutAsync(store, "u_1", ([Call("tc_0"), Call("tc_1", "list_servers")], []));
        var unfinished = (await store.GetUnfinishedAsync(Plugin, Conversation))!;
        var client = new ScriptedClient(TextRound("Neither answered."));

        await DrainAsync(AgentOver(store, client).RunStreamAsync(Turn(resume: unfinished)));

        _dispatched.Should().BeEmpty();
        var note = new ConversationOptions().CutCallNote;
        ToolMessages(client.Sent.Single()).Select(m => (m.ToolCallId, m.Content)).Should().Equal(("tc_0", note), ("tc_1", note));
        (await store.GetHistoryAsync(Plugin, Conversation)).Single().Turn!.Tools.Select(t => t.CallId).Should().Equal("tc_0", "tc_1");
    }

    [Fact]
    public async Task ARoundWithOneResult_ResumesWithThatResultAndTheOtherCallReportedAsCutOff()
    {
        var store = Open();
        await CutAsync(store, "u_1", ([Call("tc_0"), Call("tc_1", "list_servers")], [Recorded("tc_0", "running 27015")]));
        var unfinished = (await store.GetUnfinishedAsync(Plugin, Conversation))!;
        var client = new ScriptedClient(TextRound("One of two."));

        await DrainAsync(AgentOver(store, client).RunStreamAsync(Turn(resume: unfinished)));

        _dispatched.Should().BeEmpty();
        ToolMessages(client.Sent.Single()).Select(m => (m.ToolCallId, m.Content)).Should().Equal(
            ("tc_0", "running 27015"), ("tc_1", new ConversationOptions().CutCallNote));
    }

    [Fact]
    public async Task AResumedTurn_GoesOnToCallToolsUnderTheIdsAfterThoseItHolds()
    {
        var store = Open();
        await CutAsync(store, "u_1", ([Call("tc_0")], [Recorded("tc_0", "running 27015")]));
        var unfinished = (await store.GetUnfinishedAsync(Plugin, Conversation))!;
        var client = new ScriptedClient(CallRound(Call("x", "list_servers")), TextRound("Done."));

        await DrainAsync(AgentOver(store, client).RunStreamAsync(Turn(resume: unfinished)));

        _dispatched.Should().ContainSingle().Which.Name.Should().Be(new Tool("list_servers"));
        _dispatched[0].Id.Should().Be("tc_1");
        var turn = (await store.GetHistoryAsync(Plugin, Conversation)).Single().Turn!;
        turn.Tools.Select(t => t.CallId).Should().Equal("tc_0", "tc_1");
        turn.Iterations.Should().Be(3);
        Kinds().Should().Equal("started", "step", "result", "step", "result", "turn");
    }

    [Fact]
    public async Task AResumedTurn_CutOffAgain_ResumesFromTheStepsOfBothRuns()
    {
        var store = Open();
        await CutAsync(store, "u_1", ([Call("tc_0")], []));
        var first = (await store.GetUnfinishedAsync(Plugin, Conversation))!;
        using var cts = new CancellationTokenSource();
        var waiting = new TaskCompletionSource();
        _dispatcher.ExecuteAsync(Arg.Any<LlmToolCall>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                waiting.TrySetResult();
                await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());
                return new ToolOutput("never");
            });
        var agent = TestContext.RoomyAgent(
            TestScheduler.Over(new ScriptedClient(CallRound(Call("x", "list_servers")))), _dispatcher, store,
            Options.Create(new LlmAgentOptions()));
        var run = Task.Run(async () =>
        {
            try
            {
                await DrainAsync(agent.RunStreamAsync(Turn(resume: first, abandoned: () => true), cts.Token));
            }
            catch (OperationCanceledException)
            {
            }
        });
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await cts.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(30));

        var second = (await store.GetUnfinishedAsync(Plugin, Conversation))!;

        second.TurnKey.Should().Be("u_1");
        second.Rounds.Select(r => r.Calls.Select(c => c.Id).Single()).Should().Equal("tc_0", "tc_1");
        // The first call was reported as cut off when the second run began, and that answer stands.
        second.Rounds[0].Results.Single().IsError.Should().BeTrue();
        second.Rounds[1].Results.Should().BeEmpty();
    }

    // ── a message on an unfinished conversation ─────────────────────────────────────────────────

    [Fact]
    public async Task APromptOnAnUnfinishedConversation_EndsTheTurnAsInterrupted_ThenRunsWithItsStepsInTheReplay()
    {
        var store = Open();
        await CutAsync(store, "u_1", ([Call("tc_0")], [Recorded("tc_0", "running 27015")]), ([Call("tc_1", "list_servers")], []));
        var client = new ScriptedClient(TextRound("Fine."));

        await DrainAsync(AgentOver(store, client).RunStreamAsync(Turn("never mind, are you there")));

        var sent = client.Sent.Single();
        sent.Where(m => m.Role == LlmRole.User).Select(m => m.Content).Should().Equal("how is terraria", "never mind, are you there");
        // Each round replays as the response that made its call.
        sent.Where(m => m.ToolCalls is { Count: > 0 }).Select(m => m.ToolCalls!.Single().Id).Should().Equal("tc_0", "tc_1");
        // The call that never answered replays as cut off, with the call that did as it answered.
        ToolMessages(sent).Select(m => (m.ToolCallId, m.Content)).Should().Equal(("tc_0", "running 27015"), ("tc_1", new ConversationOptions().CutCallNote));
        var history = await store.GetHistoryAsync(Plugin, Conversation);
        history.Select(e => e.Turn!.Outcome).Should().Equal(TurnOutcome.Interrupted, TurnOutcome.Ok);
        history[0].Turn!.Final.Should().BeNull();
        _dispatched.Should().BeEmpty();
    }

    [Fact]
    public async Task ATurnTheHarnessRestartedInTheMiddleOf_IsUnfinishedOnTheNextOpen()
    {
        var store = Open();
        await CutAsync(store, "u_1", ([Call("tc_0")], [Recorded("tc_0", "running 27015")]), ([Call("tc_1", "list_servers")], []));

        var reopened = Open();

        var unfinished = (await reopened.GetUnfinishedAsync(Plugin, Conversation))!;
        unfinished.Rounds.Select(r => r.Results.Count).Should().Equal(1, 0);
        (await reopened.GetHistoryAsync(Plugin, Conversation)).Single().Turn!.Outcome.Should().Be(TurnOutcome.Unfinished);
    }

    // ── what the loop sends ─────────────────────────────────────────────────────────────────────

    private sealed class ScriptedClient(params LlmStreamChunk[][] rounds) : ILlmClient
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
