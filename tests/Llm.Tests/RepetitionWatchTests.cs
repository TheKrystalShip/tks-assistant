using System.Runtime.CompilerServices;

using FluentAssertions;

using Microsoft.Extensions.Options;

using NSubstitute;

using TheKrystalShip.Llm.Agent;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Tests;

/// <summary>
/// Reasoning stuck repeating one short piece is named within a few hundred characters and its generation
/// stopped; text with repeated structure is not a loop.
/// </summary>
public class RepetitionWatchTests
{
    private const string GemmaLoop = "<|channel>thought\n";

    private static (bool Looped, int Fed) Feed(RepetitionWatch watch, IEnumerable<string> deltas)
    {
        var fed = 0;
        foreach (var delta in deltas)
        {
            fed += delta.Length;
            if (watch.Observe(delta))
                return (true, fed);
        }

        return (false, fed);
    }

    // The loop as the backend streams it: a token or so at a time.
    private static IEnumerable<string> Tokens(int times)
    {
        for (var i = 0; i < times; i++)
        {
            yield return "<|channel>";
            yield return "thought";
            yield return "\n";
        }
    }

    [Fact]
    public void The_reopened_thought_channel_is_a_loop_within_a_few_hundred_characters()
    {
        var watch = new RepetitionWatch();

        var (looped, fed) = Feed(watch, Tokens(5000));

        looped.Should().BeTrue();
        fed.Should().BeLessThan(RepetitionWatch.MinSpan + 2 * GemmaLoop.Length);
        watch.Loop.Should().HaveLength(GemmaLoop.Length);
    }

    [Fact]
    public void A_loop_that_follows_real_reasoning_is_still_seen()
    {
        var watch = new RepetitionWatch();
        var reasoning = "The person wants Alien from 1979. The search returned it first, directed by Ridley Scott. ";

        var (looped, _) = Feed(watch, new[] { reasoning, reasoning }.Concat(Tokens(100)));

        looped.Should().BeTrue();
    }

    [Theory]
    [InlineData("| Server | State | Players |\n|---|---|---|\n| DeepCave | stopped | 0 |\n| MethLab | running | 2 |\n")]
    [InlineData("Searching for the film. Searching again with the year. Searching once more by director. ")]
    [InlineData("1. Alien (1979)\n2. Aliens (1986)\n3. Alien 3 (1992)\n4. Alien Resurrection (1997)\n")]
    public void Text_with_repeated_structure_is_not_a_loop(string text)
    {
        var watch = new RepetitionWatch();

        Feed(watch, Enumerable.Repeat(text, 1).Concat(text.Select(c => c.ToString())).Concat([text])).Looped.Should().BeFalse();
    }

    [Fact]
    public void A_short_rule_is_under_the_span()
    {
        var watch = new RepetitionWatch();

        Feed(watch, [new string('-', 200), "\nThe end."]).Looped.Should().BeFalse();
    }

    // ---- through the loop ------------------------------------------------------------------------------

    private static readonly LlmToolDefinition Search = LlmToolDefinition.FromSchema(
        new Tool("search_titles"), "Searches titles.",
        """{"type":"object","properties":{"query":{"type":"string"}},"required":["query"]}""");

    /// <summary>A tool call, then reasoning that reopens its channel without end, then an answer.</summary>
    private sealed class LoopsAfterTools : ILlmClient
    {
        private int _request;

        public int LoopChunksSent { get; private set; }

        public Task<Result<LlmResponse>> ChatAsync(
            IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlmToolDefinition>? tools = null,
            LlmRequestOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<LlmStreamChunk> ChatStreamAsync(
            IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlmToolDefinition>? tools = null,
            LlmRequestOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            switch (_request++)
            {
                case 0:
                    yield return new(null, [new LlmToolCall(new Tool("search_titles"), ToolArguments.Parse("""{"query":"Alien"}"""))], false);
                    yield return new(null, null, true);
                    break;
                case 1:
                    // Never ends by itself: only the reader stopping ends it.
                    for (var i = 0; i < 1_000_000; i++)
                    {
                        LoopChunksSent++;
                        yield return new LlmStreamChunk(null, null, false, ThinkingDelta: i % 3 == 0 ? "<|channel>" : i % 3 == 1 ? "thought" : "\n");
                    }

                    yield return new(null, null, true);
                    break;
                default:
                    yield return new("I found Alien (1979).", null, false);
                    yield return new(null, null, true);
                    break;
            }
        }
    }

    [Fact]
    public async Task Reasoning_that_loops_after_tool_results_is_stopped_and_the_turn_is_asked_once_more()
    {
        var tools = Substitute.For<IToolDispatcher>();
        tools.ExecuteAsync(Arg.Any<LlmToolCall>(), Arg.Any<CancellationToken>()).Returns(new ToolOutput("Alien (1979)"));
        var store = new TestConversationStore();
        var client = new LoopsAfterTools();
        var agent = TestContext.RoomyAgent(TestScheduler.Over(client), tools, store, Options.Create(new LlmAgentOptions()));

        var events = new List<AgentEvent>();
        await foreach (var ev in agent.RunStreamAsync(new AgentTurn
        {
            Plugin = "tests",
            ConversationId = "c1",
            UserPrompt = "find Alien from 1979",
            SystemPrompt = "system",
            Tools = [Search],
        }))
            events.Add(ev);

        client.LoopChunksSent.Should().BeLessThan(100, "the loop is stopped within a few hundred characters");
        events[^1].Kind.Should().Be(AgentEventKind.Final);
        events[^1].Text.Should().Be("I found Alien (1979).");
        store.Turns.Single().Outcome.Should().Be(TurnOutcome.Ok);
    }
}
