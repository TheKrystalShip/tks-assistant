using System.Runtime.CompilerServices;

using FluentAssertions;

using Microsoft.Extensions.Options;

using NSubstitute;

using TheKrystalShip.Llm.Agent;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Tests;

/// <summary>
/// The same tool failing again and again, whatever it is asked: the turn goes to a closing step with no
/// tools and a note, rather than running to the iteration cap.
/// </summary>
public class RepeatedFailureTests
{
    private static readonly LlmToolDefinition Lookup = LlmToolDefinition.FromSchema(
        new Tool("lookup"), "Looks something up.",
        """{"type":"object","properties":{"name":{"type":"string"}},"required":["name"]}""");

    private static readonly LlmToolDefinition Other = LlmToolDefinition.FromSchema(
        new Tool("other"), "Something else.",
        """{"type":"object","properties":{"name":{"type":"string"}},"required":["name"]}""");

    private readonly IToolDispatcher _tools = Substitute.For<IToolDispatcher>();
    private readonly TestConversationStore _store = new();

    /// <summary>Answers each request with the next scripted round and records what it was offered.</summary>
    private sealed class Script(params LlmStreamChunk[][] rounds) : ILlmClient
    {
        private readonly Queue<LlmStreamChunk[]> _rounds = new(rounds);

        public List<int> ToolsOffered { get; } = [];

        public List<string> LastUserMessages { get; } = [];

        public Task<Result<LlmResponse>> ChatAsync(
            IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlmToolDefinition>? tools = null,
            LlmRequestOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<LlmStreamChunk> ChatStreamAsync(
            IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlmToolDefinition>? tools = null,
            LlmRequestOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            ToolsOffered.Add(tools?.Count ?? 0);
            LastUserMessages.Add(messages.Last(m => m.Role == LlmRole.User).Content);
            await Task.Yield();
            foreach (var chunk in _rounds.Count > 0 ? _rounds.Dequeue() : Text("(nothing scripted)"))
                yield return chunk;
        }
    }

    private static LlmStreamChunk[] Call(string tool, string arguments) =>
    [
        new(null, [new LlmToolCall(new Tool(tool), ToolArguments.Parse(arguments))], false),
        new(null, null, true),
    ];

    private static LlmStreamChunk[] Text(string text) => [new(text, null, false), new(null, null, true)];

    private LlmAgent Agent(Script script, LlmAgentOptions? options = null) =>
        TestContext.RoomyAgent(TestScheduler.Over(script), _tools, _store, Options.Create(options ?? new LlmAgentOptions()));

    private static AgentTurn Turn() => new()
    {
        Plugin = "tests",
        ConversationId = "c1",
        UserPrompt = "look it up",
        SystemPrompt = "system",
        Tools = [Lookup, Other],
    };

    private static async Task<List<AgentEvent>> DrainAsync(IAsyncEnumerable<AgentEvent> events)
    {
        var collected = new List<AgentEvent>();
        await foreach (var ev in events)
            collected.Add(ev);
        return collected;
    }

    private void Fails(string tool) =>
        _tools.ExecuteAsync(Arg.Is<LlmToolCall>(c => c.Name.Name == tool), Arg.Any<CancellationToken>())
            .Returns(ToolOutput.Failure("it broke"));

    private void Succeeds(string tool) =>
        _tools.ExecuteAsync(Arg.Is<LlmToolCall>(c => c.Name.Name == tool), Arg.Any<CancellationToken>())
            .Returns(new ToolOutput("fine"));

    [Fact]
    public async Task ThreeFailuresOfOneTool_WithDifferingArguments_EndInAClosingStepWithNoTools()
    {
        Fails("lookup");
        var script = new Script(
            Call("lookup", """{"name":"a"}"""), Call("lookup", """{"name":"b"}"""), Call("lookup", """{"name":"c"}"""),
            Text("The lookup kept failing; try again later."));

        var events = await DrainAsync(Agent(script).RunStreamAsync(Turn()));

        script.ToolsOffered.Should().Equal(2, 2, 2, 0);
        script.LastUserMessages[^1].Should().Contain("The lookup tool has failed several times in a row")
            .And.Contain("what went wrong and what they could do");
        events[^1].Kind.Should().Be(AgentEventKind.Final);
        events[^1].Text.Should().Be("The lookup kept failing; try again later.");
        _store.Turns.Single().Outcome.Should().Be(TurnOutcome.CapHit);
        _store.Turns.Single().Tools.Should().HaveCount(3);
    }

    [Fact]
    public async Task TwoFailingCallsOfOneTool_AlternatingBetweenTwoArguments_TripItToo()
    {
        Fails("lookup");
        var script = new Script(
            Call("lookup", """{"name":"a"}"""), Call("lookup", """{"name":"b"}"""), Call("lookup", """{"name":"a"}"""),
            Text("Giving up."));

        await DrainAsync(Agent(script).RunStreamAsync(Turn()));

        script.ToolsOffered.Should().Equal(2, 2, 2, 0);
    }

    [Fact]
    public async Task ASuccess_StartsTheCountAgain()
    {
        var results = new Queue<ToolOutput>(
            [ToolOutput.Failure("no"), ToolOutput.Failure("no"), new ToolOutput("fine"), ToolOutput.Failure("no"), ToolOutput.Failure("no")]);
        _tools.ExecuteAsync(Arg.Any<LlmToolCall>(), Arg.Any<CancellationToken>()).Returns(_ => results.Dequeue());
        var script = new Script(
            Call("lookup", """{"name":"a"}"""), Call("lookup", """{"name":"b"}"""), Call("lookup", """{"name":"c"}"""),
            Call("lookup", """{"name":"d"}"""), Call("lookup", """{"name":"e"}"""), Text("Answer."));

        var events = await DrainAsync(Agent(script).RunStreamAsync(Turn()));

        script.ToolsOffered.Should().OnlyContain(n => n == 2, "four failures in all, never three in a row");
        events[^1].Text.Should().Be("Answer.");
        _store.Turns.Single().Outcome.Should().Be(TurnOutcome.Ok);
    }

    [Fact]
    public async Task AnotherToolsResult_StartsTheCountAgain()
    {
        Fails("lookup");
        Fails("other");
        var script = new Script(
            Call("lookup", """{"name":"a"}"""), Call("lookup", """{"name":"b"}"""), Call("other", """{"name":"x"}"""),
            Call("lookup", """{"name":"c"}"""), Call("lookup", """{"name":"d"}"""), Text("Answer."));

        var events = await DrainAsync(Agent(script).RunStreamAsync(Turn()));

        script.ToolsOffered.Should().OnlyContain(n => n == 2);
        events[^1].Text.Should().Be("Answer.");
    }

    [Fact]
    public async Task CallsThatFailTheSchema_Count_AndNeverReachTheTool()
    {
        var script = new Script(
            Call("lookup", "{}"), Call("lookup", """{"nam":"a"}"""), Call("lookup", """{"name":{"a":1}}"""),
            Text("It would not take my input."));

        var events = await DrainAsync(Agent(script).RunStreamAsync(Turn()));

        script.ToolsOffered.Should().Equal(2, 2, 2, 0);
        await _tools.DidNotReceive().ExecuteAsync(Arg.Any<LlmToolCall>(), Arg.Any<CancellationToken>());
        events[^1].Text.Should().Be("It would not take my input.");
    }

    [Fact]
    public async Task ACallRefusedForItsInput_SentAgainUnchanged_EndsTheTurnAtTheSecond()
    {
        var script = new Script(
            Call("lookup", """{"nam":"a"}"""), Call("lookup", """{"nam":"a"}"""), Text("I could not make that request."));

        var events = await DrainAsync(Agent(script).RunStreamAsync(Turn()));

        script.ToolsOffered.Should().Equal(2, 2, 0);
        await _tools.DidNotReceive().ExecuteAsync(Arg.Any<LlmToolCall>(), Arg.Any<CancellationToken>());
        events[^1].Text.Should().Be("I could not make that request.");
        _store.Turns.Single().Outcome.Should().Be(TurnOutcome.CapHit);
    }

    [Fact]
    public async Task TheClosingNote_CarriesTheToolsLastAnswer()
    {
        var script = new Script(
            Call("lookup", """{"nam":"a"}"""), Call("lookup", """{"nam":"a"}"""), Text("No."));

        await DrainAsync(Agent(script).RunStreamAsync(Turn()));

        script.LastUserMessages[^1].Should()
            .Contain("missing required property 'name'")
            .And.Contain("'nam' is not a property; the properties are: name")
            .And.Contain("do not suggest trying again later");
    }

    [Fact]
    public async Task AnIdenticalRepeat_IsStillRefusedOnItsOwn()
    {
        Succeeds("lookup");
        var script = new Script(
            Call("lookup", """{"name":"a"}"""), Call("lookup", """{"name":"a"}"""), Call("lookup", """{"name":"a"}"""),
            Text("Done."));

        await DrainAsync(Agent(script).RunStreamAsync(Turn()));

        await _tools.Received(2).ExecuteAsync(Arg.Any<LlmToolCall>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AFailingToolThatStaysIdentical_IsRefusedThenEndsTheTurnAtTheLimit()
    {
        Fails("lookup");
        var script = new Script(
            Call("lookup", """{"name":"a"}"""), Call("lookup", """{"name":"a"}"""), Call("lookup", """{"name":"a"}"""),
            Text("It failed."));

        await DrainAsync(Agent(script).RunStreamAsync(Turn()));

        script.ToolsOffered.Should().Equal(2, 2, 2, 0);
        await _tools.Received(2).ExecuteAsync(Arg.Any<LlmToolCall>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TheLimitIsASetting_AndZeroTurnsTheGuardOff()
    {
        Fails("lookup");
        var two = new Script(Call("lookup", """{"name":"a"}"""), Call("lookup", """{"name":"b"}"""), Text("Stopped."));
        await DrainAsync(Agent(two, new LlmAgentOptions { RepeatedFailureLimit = 2 }).RunStreamAsync(Turn()));
        two.ToolsOffered.Should().Equal(2, 2, 0);

        var off = new Script(
            Call("lookup", """{"name":"a"}"""), Call("lookup", """{"name":"b"}"""), Call("lookup", """{"name":"c"}"""),
            Call("lookup", """{"name":"d"}"""), Text("Answer."));
        await DrainAsync(Agent(off, new LlmAgentOptions { RepeatedFailureLimit = 0 }).RunStreamAsync(Turn()));
        off.ToolsOffered.Should().OnlyContain(n => n == 2);
    }

    [Fact]
    public async Task AClosingStepThatSaysNothing_GetsTheCannedReplyNamingTheTool()
    {
        Fails("lookup");
        var script = new Script(
            Call("lookup", """{"name":"a"}"""), Call("lookup", """{"name":"b"}"""), Call("lookup", """{"name":"c"}"""),
            [new LlmStreamChunk(null, null, true)]);

        var events = await DrainAsync(Agent(script).RunStreamAsync(Turn()));

        events[^1].Text.Should().Be("I couldn't get that to work: the lookup step kept failing. Could you rephrase, or try again later?");
        events.Where(e => e.Kind == AgentEventKind.Token).Select(e => e.Text).Should().Contain(events[^1].Text);
    }
}
