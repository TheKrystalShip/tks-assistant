using System.Runtime.CompilerServices;

using FluentAssertions;

using Microsoft.Extensions.Options;

using NSubstitute;

using TheKrystalShip.Llm.Agent;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Tests;

/// <summary>
/// What a host that runs its tools somewhere else needs of the loop: a dispatcher of its own for each
/// turn, a dispatcher's own measure of how long a call took, a turn that ends when its tools say so,
/// and a reminder that reaches the model on the latest user message without reaching the record.
/// </summary>
public class LlmAgentTurnSeamTests
{
    private static readonly LlmToolDefinition Lookup = LlmToolDefinition.FromSchema(
        new Tool("lookup"), "Looks something up.", """{"type":"object","properties":{"name":{"type":"string"}}}""");

    private readonly IToolDispatcher _registered = Substitute.For<IToolDispatcher>();
    private readonly TestConversationStore _store = new();

    private LlmAgent CreateAgent(Rounds client) => TestContext.RoomyAgent(
        TestScheduler.Over(client), _registered, _store, Options.Create(new LlmAgentOptions()));

    private static AgentTurn Turn() => new()
    {
        Plugin = "tests",
        ConversationId = "c1",
        UserPrompt = "look it up",
        SystemPrompt = "system",
        Tools = [Lookup],
    };

    private static LlmStreamChunk[] Call(params string[] names) =>
    [
        new(null, names.Select(_ => new LlmToolCall(new Tool("lookup"), ToolArguments.Parse("""{"name":"x"}"""))).ToArray(), false),
        new(null, null, true),
    ];

    private static LlmStreamChunk[] Text(string text) => [new(text, null, false), new(null, null, true)];

    private static async Task<List<AgentEvent>> DrainAsync(IAsyncEnumerable<AgentEvent> events)
    {
        var collected = new List<AgentEvent>();
        await foreach (var ev in events)
            collected.Add(ev);
        return collected;
    }

    [Fact]
    public async Task ATurnsOwnDispatcher_RunsItsCalls_InPlaceOfTheRegisteredOne()
    {
        var own = Substitute.For<IToolDispatcher>();
        own.ExecuteAsync(Arg.Any<LlmToolCall>(), Arg.Any<CancellationToken>()).Returns(new ToolOutput("from the turn"));

        var events = await DrainAsync(CreateAgent(new Rounds(Call("lookup"), Text("ok")))
            .RunStreamAsync(Turn() with { Dispatcher = own }));

        events.Single(e => e.Kind == AgentEventKind.ToolResult).ToolSummary.Should().Be("from the turn");
        await _registered.DidNotReceive().ExecuteAsync(Arg.Any<LlmToolCall>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ADispatchersOwnDuration_IsWhatTheEventAndTheRecordCarry()
    {
        _registered.ExecuteAsync(Arg.Any<LlmToolCall>(), Arg.Any<CancellationToken>())
            .Returns(new ToolOutput("done", DurationMs: 4321));

        var events = await DrainAsync(CreateAgent(new Rounds(Call("lookup"), Text("ok"))).RunStreamAsync(Turn()));

        events.Single(e => e.Kind == AgentEventKind.ToolResult).ToolDurationMs.Should().Be(4321);
        _store.Turns.Single().Tools.Single().DurationMs.Should().Be(4321);
    }

    [Fact]
    public async Task WithoutAReportedDuration_TheEventCarriesTheMeasuredOne()
    {
        _registered.ExecuteAsync(Arg.Any<LlmToolCall>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                await Task.Delay(60);
                return new ToolOutput("done");
            });

        var events = await DrainAsync(CreateAgent(new Rounds(Call("lookup"), Text("ok"))).RunStreamAsync(Turn()));

        events.Single(e => e.Kind == AgentEventKind.ToolResult).ToolDurationMs.Should().BeGreaterThanOrEqualTo(50);
    }

    [Fact]
    public async Task ARoundWhoseEveryResultTerminates_EndsTheTurn_WithoutAnotherModelCall()
    {
        _registered.ExecuteAsync(Arg.Any<LlmToolCall>(), Arg.Any<CancellationToken>())
            .Returns(new ToolOutput("rendered", Terminate: true));
        var client = new Rounds(Call("lookup", "lookup"), Text("never said"));

        var events = await DrainAsync(CreateAgent(client).RunStreamAsync(Turn()));

        client.Calls.Should().Be(1);
        events[^1].Kind.Should().Be(AgentEventKind.Final);
        events[^1].Text.Should().BeEmpty();
        var recorded = _store.Turns.Single();
        recorded.Outcome.Should().Be(TurnOutcome.Ok);
        recorded.Tools.Should().HaveCount(2);
    }

    [Fact]
    public async Task ARoundWithOneResultThatDoesNotTerminate_KeepsGoing()
    {
        var results = new Queue<ToolOutput>([new ToolOutput("a", Terminate: true), new ToolOutput("b")]);
        _registered.ExecuteAsync(Arg.Any<LlmToolCall>(), Arg.Any<CancellationToken>())
            .Returns(_ => results.Dequeue());
        var client = new Rounds(Call("lookup", "lookup"), Text("finished"));

        var events = await DrainAsync(CreateAgent(client).RunStreamAsync(Turn()));

        client.Calls.Should().Be(2);
        events[^1].Text.Should().Be("finished");
    }

    [Fact]
    public async Task ARoundWithAResultThatEndsTheTurn_EndsIt_AfterTheOtherCallsFinish()
    {
        var results = new Queue<ToolOutput>([new ToolOutput("reading"), new ToolOutput("asked", EndsTurn: true)]);
        _registered.ExecuteAsync(Arg.Any<LlmToolCall>(), Arg.Any<CancellationToken>())
            .Returns(_ => results.Dequeue());
        var client = new Rounds(Call("lookup", "lookup"), Text("never said"));

        var events = await DrainAsync(CreateAgent(client).RunStreamAsync(Turn()));

        client.Calls.Should().Be(1);
        events.Count(e => e.Kind == AgentEventKind.ToolResult).Should().Be(2);
        events[^1].Kind.Should().Be(AgentEventKind.Final);
        events[^1].Text.Should().BeEmpty();
        _store.Turns.Single().Tools.Should().HaveCount(2);
    }

    [Fact]
    public async Task AReminder_FollowsTheUsersMessage_AndIsNotRecorded()
    {
        var client = new Rounds(Text("ok"));

        await DrainAsync(CreateAgent(client).RunStreamAsync(Turn() with { Reminder = "<reminder>it is noon</reminder>" }));

        client.Sent.Single()[^1].Content.Should().Be("look it up\n\n<reminder>it is noon</reminder>");
        _store.Turns.Single().UserPrompt.Should().Be("look it up");
    }

    [Fact]
    public async Task APreamble_StandsBetweenTheSystemPromptAndTheConversation_AndIsNotRecorded()
    {
        var client = new Rounds(Text("ok"));

        await DrainAsync(CreateAgent(client).RunStreamAsync(Turn() with { Preamble = "<person>\n- Name: Heisen\n</person>" }));

        var sent = client.Sent.Single();
        sent[0].Role.Should().Be(LlmRole.System);
        sent[1].Should().Match<LlmMessage>(m => m.Role == LlmRole.System && m.Content == "<person>\n- Name: Heisen\n</person>");
        sent[^1].Content.Should().Be("look it up");
        _store.Turns.Single().UserPrompt.Should().Be("look it up");
    }

    [Fact]
    public async Task WithoutAReminder_TheUsersMessageIsSentAsWritten()
    {
        var client = new Rounds(Text("ok"));

        await DrainAsync(CreateAgent(client).RunStreamAsync(Turn()));

        client.Sent.Single()[^1].Content.Should().Be("look it up");
    }

    /// <summary>A model that answers each request with the next scripted round and records what it was sent.</summary>
    private sealed class Rounds(params LlmStreamChunk[][] rounds) : ILlmClient
    {
        private readonly Queue<LlmStreamChunk[]> _rounds = new(rounds);

        public List<List<LlmMessage>> Sent { get; } = [];

        public int Calls { get; private set; }

        public Task<Result<LlmResponse>> ChatAsync(
            IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlmToolDefinition>? tools = null,
            LlmRequestOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("This fake only streams.");

        public async IAsyncEnumerable<LlmStreamChunk> ChatStreamAsync(
            IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlmToolDefinition>? tools = null,
            LlmRequestOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Sent.Add([.. messages]);
            Calls++;
            await Task.Yield();
            foreach (var chunk in _rounds.Count > 0 ? _rounds.Dequeue() : [])
                yield return chunk;
        }
    }
}
