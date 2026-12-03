using System.Runtime.CompilerServices;

using FluentAssertions;

using Microsoft.Extensions.Options;

using NSubstitute;

using TheKrystalShip.Llm.Agent;
using TheKrystalShip.Llm.Backends.LlamaCpp;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Tests;

/// <summary>
/// What a host that meters its turns needs of the loop: a closing event for every model request with
/// the backend's token accounting, a gate refusal told apart from a tool's own failure, and tools that
/// become available partway through a turn.
/// </summary>
public class LlmAgentStepSeamTests
{
    private static readonly LlmToolDefinition Lookup = LlmToolDefinition.FromSchema(
        new Tool("lookup"), "Looks something up.", """{"type":"object","properties":{"name":{"type":"string"}}}""");

    private readonly IToolDispatcher _dispatcher = Substitute.For<IToolDispatcher>();
    private readonly TestConversationStore _store = new();

    private LlmAgent CreateAgent(Rounds client) => TestContext.RoomyAgent(
        TestScheduler.Over(client), _dispatcher, _store, Options.Create(new LlmAgentOptions()));

    private static AgentTurn Turn() => new()
    {
        Plugin = "tests",
        ConversationId = "c1",
        UserPrompt = "look it up",
        SystemPrompt = "system",
        Tools = [Lookup],
    };

    private static LlmStreamChunk[] Call(string name, LlmUsage? usage = null) =>
    [
        new(null, [new LlmToolCall(new Tool(name), ToolArguments.Parse("""{"name":"x"}"""))], false),
        new(null, null, true, usage),
    ];

    private static LlmStreamChunk[] Text(string text, LlmUsage? usage = null) =>
        [new(text, null, false), new(null, null, true, usage)];

    private static async Task<List<AgentEvent>> DrainAsync(IAsyncEnumerable<AgentEvent> events)
    {
        var collected = new List<AgentEvent>();
        await foreach (var ev in events)
            collected.Add(ev);
        return collected;
    }

    [Fact]
    public async Task EveryRequest_ClosesWithAStepEndedEvent_CarryingItsUsage()
    {
        _dispatcher.ExecuteAsync(Arg.Any<LlmToolCall>(), Arg.Any<CancellationToken>()).Returns(new ToolOutput("found"));
        var client = new Rounds(
            Call("lookup", new LlmUsage(100, 10, 4096, CachedTokens: 90)),
            Text("done", new LlmUsage(140, 5, 4096, CachedTokens: 130)));

        var events = await DrainAsync(CreateAgent(client).RunStreamAsync(Turn()));

        var steps = events.Where(e => e.Kind == AgentEventKind.StepEnded).Select(e => e.Usage!).ToList();
        steps.Select(u => (u.PromptTokens, u.CachedTokens, u.ResponseTokens))
            .Should().Equal((100, 90, 10), (140, 130, 5));
        events.Select(e => e.Kind).Should().ContainInOrder(
            AgentEventKind.StepEnded, AgentEventKind.ToolStart, AgentEventKind.ToolResult,
            AgentEventKind.Token, AgentEventKind.StepEnded, AgentEventKind.Final);
    }

    [Fact]
    public async Task ARequestWhoseBackendReportedNoUsage_HasNoStepEndedEvent()
    {
        var events = await DrainAsync(CreateAgent(new Rounds(Text("hello"))).RunStreamAsync(Turn()));

        events.Should().NotContain(e => e.Kind == AgentEventKind.StepEnded);
    }

    [Fact]
    public async Task TheSameInvalidCall_RoundAfterRound_IsClosedByTheGuard_RatherThanRunUntilTheTurnTimesOut()
    {
        var pick = LlmToolDefinition.FromSchema(
            new Tool("pick"), "Picks one.",
            """{"type":"object","properties":{"name":{"type":"string","enum":["new-server"]}},"required":["name"],"additionalProperties":false}""");
        LlmStreamChunk[] invalid =
        [
            new(null, [new LlmToolCall(new Tool("pick"), ToolArguments.Parse("""{"name":"nothing-like-it"}"""))], false),
            new(null, null, true),
        ];
        var client = new Rounds([.. Enumerable.Repeat(invalid, 40), Text("I could not pick one.")]);

        var events = await DrainAsync(CreateAgent(client).RunStreamAsync(Turn() with { Tools = [pick] }));

        // The model is then asked with its tools disabled, which a real backend holds it to; this fake answers regardless.
        events.Where(e => e.Kind == AgentEventKind.ToolResult).Select(e => e.ToolSummary)
            .Should().Contain(x => x!.Contains("was not run again"), "the guard counts the refused input as a failure");
        client.ToolChoices.Should().Contain("none");
        await _dispatcher.DidNotReceive().ExecuteAsync(Arg.Any<LlmToolCall>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AToolsOwnFailure_IsAnError()
    {
        _dispatcher.ExecuteAsync(Arg.Any<LlmToolCall>(), Arg.Any<CancellationToken>()).Returns(ToolOutput.Failure("broke"));

        var events = await DrainAsync(CreateAgent(new Rounds(Call("lookup"), Text("ok"))).RunStreamAsync(Turn()));

        var result = events.Single(e => e.Kind == AgentEventKind.ToolResult);
        result.ToolIsError.Should().BeTrue();
    }

    [Fact]
    public void TheLlamaCppParser_ReadsCachedTokens_FromTheUsageDetails()
    {
        var parser = new LlamaCppStreamParser(4096);
        parser.ParseFrame(
            """data: {"choices":[],"usage":{"prompt_tokens":120,"completion_tokens":8,"prompt_tokens_details":{"cached_tokens":96}}}""");

        var done = parser.ParseFrame("data: [DONE]")!;

        done.Usage!.CachedTokens.Should().Be(96);
        done.Usage.PromptTokens.Should().Be(120);
    }

    [Fact]
    public void TheLlamaCppParser_FallsBackToTheTimingsCacheCount()
    {
        var parser = new LlamaCppStreamParser(4096);
        parser.ParseFrame(
            """data: {"choices":[],"usage":{"prompt_tokens":120,"completion_tokens":8},"timings":{"cache_n":100,"prompt_n":20}}""");

        parser.ParseFrame("data: [DONE]")!.Usage!.CachedTokens.Should().Be(100);
    }

    [Fact]
    public void TheLlamaCppParser_ReportsCachedTokensAsUnknown_WhenTheServerSaysNothing()
    {
        var parser = new LlamaCppStreamParser(4096);
        parser.ParseFrame("""data: {"choices":[],"usage":{"prompt_tokens":120,"completion_tokens":8}}""");

        parser.ParseFrame("data: [DONE]")!.Usage!.CachedTokens.Should().BeNull();
    }

    /// <summary>A model that answers each request with the next scripted round, and records the tool choice it was sent.</summary>
    private sealed class Rounds(params LlmStreamChunk[][] rounds) : ILlmClient
    {
        private readonly Queue<LlmStreamChunk[]> _rounds = new(rounds);

        /// <summary>The tool choice each request was sent with.</summary>
        public List<string?> ToolChoices { get; } = [];

        public Task<Result<LlmResponse>> ChatAsync(
            IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlmToolDefinition>? tools = null,
            LlmRequestOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("This fake only streams.");

        public async IAsyncEnumerable<LlmStreamChunk> ChatStreamAsync(
            IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlmToolDefinition>? tools = null,
            LlmRequestOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            ToolChoices.Add(options?.ToolChoice);
            await Task.Yield();
            foreach (var chunk in _rounds.Count > 0 ? _rounds.Dequeue() : [])
                yield return chunk;
        }
    }
}
