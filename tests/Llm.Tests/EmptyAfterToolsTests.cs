using System.Runtime.CompilerServices;

using FluentAssertions;

using Microsoft.Extensions.Options;

using NSubstitute;

using TheKrystalShip.Llm.Agent;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Tests;

/// <summary>
/// A model that writes nothing after its tool results is asked again, in the harness's voice, then once more with its
/// tools disabled; one that writes nothing to the person's own message, or after both, ends on the canned reply.
/// </summary>
public class EmptyAfterToolsTests
{
    private static readonly LlmToolDefinition Lookup = LlmToolDefinition.FromSchema(
        new Tool("lookup"), "Looks something up.",
        """{"type":"object","properties":{"name":{"type":"string"}},"required":["name"]}""");

    private readonly IToolDispatcher _tools = Substitute.For<IToolDispatcher>();
    private readonly TestConversationStore _store = new();

    /// <summary>Answers each request with the next scripted round and records the last message of each.</summary>
    private sealed class Script(params LlmStreamChunk[][] rounds) : ILlmClient
    {
        private readonly Queue<LlmStreamChunk[]> _rounds = new(rounds);

        public List<LlmMessage> LastMessages { get; } = [];

        public List<string?> Choices { get; } = [];

        public Task<Result<LlmResponse>> ChatAsync(
            IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlmToolDefinition>? tools = null,
            LlmRequestOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<LlmStreamChunk> ChatStreamAsync(
            IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlmToolDefinition>? tools = null,
            LlmRequestOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            LastMessages.Add(messages[^1]);
            Choices.Add(options?.ToolChoice);
            await Task.Yield();
            foreach (var chunk in _rounds.Count > 0 ? _rounds.Dequeue() : Text("(nothing scripted)"))
                yield return chunk;
        }
    }

    private static LlmStreamChunk[] Call() =>
    [
        new(null, [new LlmToolCall(new Tool("lookup"), ToolArguments.Parse("""{"name":"a"}"""))], false),
        new(null, null, true),
    ];

    private static LlmStreamChunk[] Text(string text) => [new(text, null, false), new(null, null, true)];

    private static LlmStreamChunk[] Nothing() => [new(null, null, true)];

    private LlmAgent Agent(Script script) =>
        TestContext.RoomyAgent(TestScheduler.Over(script), _tools, _store, Options.Create(new LlmAgentOptions()));

    private static AgentTurn Turn() => new()
    {
        Plugin = "tests",
        ConversationId = "c1",
        UserPrompt = "what's running?",
        SystemPrompt = "system",
        Tools = [Lookup],
    };

    private static async Task<List<AgentEvent>> DrainAsync(IAsyncEnumerable<AgentEvent> events)
    {
        var collected = new List<AgentEvent>();
        await foreach (var ev in events)
            collected.Add(ev);
        return collected;
    }

    public EmptyAfterToolsTests() =>
        _tools.ExecuteAsync(Arg.Any<LlmToolCall>(), Arg.Any<CancellationToken>()).Returns(new ToolOutput("two servers running"));

    [Fact]
    public async Task Nothing_written_after_tool_results_is_asked_for_once_more_and_the_answer_stands()
    {
        var script = new Script(Call(), Nothing(), Text("Two servers are running."));

        var events = await DrainAsync(Agent(script).RunStreamAsync(Turn()));

        script.LastMessages.Should().HaveCount(3);
        script.LastMessages[2].Role.Should().Be(LlmRole.User);
        script.LastMessages[2].Content.Should().StartWith("<reply-review>").And.Contain("tool results");
        events[^1].Kind.Should().Be(AgentEventKind.Final);
        events[^1].Text.Should().Be("Two servers are running.");
        _store.Turns.Single().Outcome.Should().Be(TurnOutcome.Ok);
    }

    [Fact]
    public async Task Nothing_written_after_both_asks_ends_on_the_canned_reply()
    {
        var script = new Script(Call(), Nothing(), Nothing(), Nothing());

        var events = await DrainAsync(Agent(script).RunStreamAsync(Turn()));

        script.LastMessages.Should().HaveCount(4, "two more rounds, and no more");
        script.Choices.Should().Equal(null, null, null, "none");
        events[^1].Text.Should().Be(new LlmAgentOptions().EmptyReplyReply);
        _store.Turns.Single().Outcome.Should().Be(TurnOutcome.Empty);
    }

    [Fact]
    public async Task Nothing_written_to_the_persons_own_message_is_not_asked_again()
    {
        var script = new Script(Nothing(), Text("never reached"));

        var events = await DrainAsync(Agent(script).RunStreamAsync(Turn()));

        script.LastMessages.Should().ContainSingle();
        events[^1].Text.Should().Be(new LlmAgentOptions().EmptyReplyReply);
        _store.Turns.Single().Outcome.Should().Be(TurnOutcome.Empty);
    }

    private const string Echo =
        "[OUT-OF-BAND USER MESSAGE \u2014 a direct message from the user, delivered once at this position; Remind me in 3 minutes]";

    private static LlmStreamChunk[] Pieces(params string[] pieces) =>
        [.. pieces.Select(p => new LlmStreamChunk(p, null, false)), new(null, null, true)];

    [Theory]
    [InlineData(Echo + "|\nI have set a timer.")]
    [InlineData("[OUT-OF-BAND| USER MESS|AGE \u2014 x]|\n|I have set| a timer.")]
    [InlineData("[/OUT-OF-BAND USER MESSAGE]\nI have set a timer.")]
    [InlineData("I have set| a timer.\n[OUT-OF-BAND USER MESSAGE \u2014 A picture was shown to you| here, for this turn only.]")]
    public async Task A_reply_never_carries_the_steering_marker_on_the_stream_or_in_the_record(string pieceList)
    {
        var script = new Script(Call(), Pieces(pieceList.Split('|')));

        var events = await DrainAsync(Agent(script).RunStreamAsync(Turn()));

        var streamed = string.Concat(events.Where(e => e.Kind == AgentEventKind.Token).Select(e => e.Text));
        streamed.Should().Be("I have set a timer.");
        events[^1].Text.Should().Be("I have set a timer.");
        _store.Turns.Single().Final.Should().Be("I have set a timer.");
    }

    [Fact]
    public async Task A_marker_line_inside_a_reply_goes_and_the_lines_around_it_keep_their_break()
    {
        var script = new Script(Call(), Pieces("Here it is.\n[OUT-OF-BAND", " USER MESSAGE \u2014 x]\n", "It is from yesterday."));

        var events = await DrainAsync(Agent(script).RunStreamAsync(Turn()));

        string.Concat(events.Where(e => e.Kind == AgentEventKind.Token).Select(e => e.Text)).Should().Be("Here it is.\nIt is from yesterday.");
        events[^1].Text.Should().Be("Here it is.\nIt is from yesterday.");
    }

    [Fact]
    public async Task A_reply_that_starts_with_a_bracket_is_shown_whole()
    {
        var script = new Script(Call(), Pieces("[OUT", "PUT] is ", "ready."));

        var events = await DrainAsync(Agent(script).RunStreamAsync(Turn()));

        string.Concat(events.Where(e => e.Kind == AgentEventKind.Token).Select(e => e.Text)).Should().Be("[OUTPUT] is ready.");
        events[^1].Text.Should().Be("[OUTPUT] is ready.");
    }
}
