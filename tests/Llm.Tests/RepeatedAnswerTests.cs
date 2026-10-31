using System.Runtime.CompilerServices;

using FluentAssertions;

using Microsoft.Extensions.Options;

using NSubstitute;

using TheKrystalShip.Llm.Agent;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Tests;

/// <summary>
/// A call made again later in the turn runs, and when it answers as it did before the model is told so,
/// so a search that found nothing is not run a third time in hope.
/// </summary>
public class RepeatedAnswerTests
{
    private static readonly LlmToolDefinition Lookup = LlmToolDefinition.FromSchema(
        new Tool("lookup"), "Looks something up.",
        """{"type":"object","properties":{"name":{"type":"string"}},"required":["name"]}""");

    private readonly IToolDispatcher _tools = Substitute.For<IToolDispatcher>();
    private readonly TestConversationStore _store = new();

    /// <summary>Answers each request with the next scripted round and records the tool results it was shown.</summary>
    private sealed class Script(params LlmStreamChunk[][] rounds) : ILlmClient
    {
        private readonly Queue<LlmStreamChunk[]> _rounds = new(rounds);

        public List<string> LastToolResults { get; } = [];

        public Task<Result<LlmResponse>> ChatAsync(
            IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlmToolDefinition>? tools = null,
            LlmRequestOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<LlmStreamChunk> ChatStreamAsync(
            IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlmToolDefinition>? tools = null,
            LlmRequestOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (messages[^1].Role == LlmRole.Tool)
                LastToolResults.Add(messages[^1].Content);
            await Task.Yield();
            foreach (var chunk in _rounds.Count > 0 ? _rounds.Dequeue() : Text("(nothing scripted)"))
                yield return chunk;
        }
    }

    private static LlmStreamChunk[] Call(string arguments) =>
    [
        new(null, [new LlmToolCall(new Tool("lookup"), ToolArguments.Parse(arguments))], false),
        new(null, null, true),
    ];

    private static LlmStreamChunk[] Text(string text) => [new(text, null, false), new(null, null, true)];

    private LlmAgent Agent(Script script) =>
        TestContext.RoomyAgent(TestScheduler.Over(script), _tools, _store, Options.Create(new LlmAgentOptions()));

    private static AgentTurn Turn() => new()
    {
        Plugin = "tests",
        ConversationId = "c1",
        UserPrompt = "look it up",
        SystemPrompt = "system",
        Tools = [Lookup],
    };

    private static async Task DrainAsync(IAsyncEnumerable<AgentEvent> events)
    {
        await foreach (var _ in events)
        {
        }
    }

    private void Answers(params string[] outputs)
    {
        var queue = new Queue<string>(outputs);
        _tools.ExecuteAsync(Arg.Any<LlmToolCall>(), Arg.Any<CancellationToken>())
            .Returns(_ => new ToolOutput(queue.Dequeue()));
    }

    [Fact]
    public async Task A_call_made_again_with_calls_between_that_answers_the_same_is_noted_as_such()
    {
        Answers("nothing matches 'a'", "found b", "nothing matches 'a'");
        var script = new Script(Call("""{"name":"a"}"""), Call("""{"name":"b"}"""), Call("""{"name":"a"}"""), Text("done"));

        await DrainAsync(Agent(script).RunStreamAsync(Turn()));

        script.LastToolResults.Should().HaveCount(3);
        script.LastToolResults[0].Should().NotContain("already made this turn");
        script.LastToolResults[1].Should().NotContain("already made this turn");
        script.LastToolResults[2].Should().StartWith("nothing matches 'a'").And.Contain("already made this turn");
        _tools.ReceivedCalls().Should().HaveCount(3, "a call made again still runs");
    }

    [Fact]
    public async Task A_call_made_again_whose_answer_changed_is_read_as_it_is()
    {
        Answers("starting", "other", "running");
        var script = new Script(Call("""{"name":"a"}"""), Call("""{"name":"b"}"""), Call("""{"name":"a"}"""), Text("done"));

        await DrainAsync(Agent(script).RunStreamAsync(Turn()));

        script.LastToolResults[2].Should().Be("running");
    }
}
