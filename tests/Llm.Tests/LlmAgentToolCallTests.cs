using System.Runtime.CompilerServices;
using System.Text.Json;

using FluentAssertions;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using NSubstitute;

using TheKrystalShip.Llm.Agent;
using TheKrystalShip.Llm.Infrastructure;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Tests;

/// <summary>
/// What the loop does with the tool calls a model makes: repair before validation, refusals the model
/// reads instead of a failed turn, the repeated-call guard, the closing step at the iteration cap, how
/// a result is shortened, and the error flag on events and records. Each behaviour is checked through
/// the streaming entry point and, where the answer differs by entry point, the buffered one.
/// </summary>
public class LlmAgentToolCallTests
{
    private const string Conversation = "cli:tools";

    private static readonly LlmToolDefinition Control = LlmToolDefinition.FromSchema(
        new Tool("server_control"),
        "Starts or stops a server.",
        """
        {
          "type": "object",
          "properties": {
            "instance": { "type": "string" },
            "verb":     { "type": "string", "enum": ["start", "stop"] },
            "port":     { "type": "integer" },
            "force":    { "type": "boolean" },
            "tags":     { "type": "array", "items": { "type": "string" } }
          },
          "required": ["instance", "verb"],
          "additionalProperties": false
        }
        """);

    private static readonly LlmToolDefinition Listing = LlmToolDefinition.FromSchema(
        new Tool("list_servers"), "Lists servers.", """{"type":"object"}""");

    private readonly IToolDispatcher _dispatcher = Substitute.For<IToolDispatcher>();
    private readonly TestConversationStore _store = new();
    private readonly List<LlmToolCall> _dispatched = [];

    private LlmAgent CreateAgent(ScriptedClient client, int maxIterations = 8, int maxToolOutputChars = 1500)
    {
        _dispatcher.ExecuteAsync(Arg.Any<LlmToolCall>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                _dispatched.Add(call.Arg<LlmToolCall>());
                return new ToolOutput("Done.");
            });
        var options = Options.Create(new LlmAgentOptions
        {
            MaxIterations = maxIterations,
            MaxToolOutputChars = maxToolOutputChars,
        });
        return TestContext.RoomyAgent(TestScheduler.Over(client), _dispatcher, _store, options);
    }

    private static AgentTurn Turn(params LlmToolDefinition[] tools) => new()
    {
        Plugin = "tests",
        ConversationId = Conversation,
        UserPrompt = "do the thing",
        SystemPrompt = "system",
        Tools = tools.Length == 0 ? [Control, Listing] : tools,
    };

    private static JsonElement Args(string json) => ToolArguments.Parse(json);

    private static LlmStreamChunk[] CallRound(string name, string argumentsJson) =>
    [
        new(null, new[] { new LlmToolCall(new Tool(name), Args(argumentsJson)) }, false),
        new(null, null, true),
    ];

    private static LlmStreamChunk[] TextRound(string text) => [new(text, null, false), new(null, null, true)];

    private static async Task<List<AgentEvent>> DrainAsync(IAsyncEnumerable<AgentEvent> events)
    {
        var collected = new List<AgentEvent>();
        await foreach (var ev in events)
            collected.Add(ev);
        return collected;
    }

    private static IEnumerable<LlmMessage> ToolMessages(IReadOnlyList<LlmMessage> sent) =>
        sent.Where(m => m.Role == LlmRole.Tool);

    // ── repair ──────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task AToolNameInTheWrongCase_IsMappedToTheOfferedTool_AndTheRepairedCallIsWhatRuns()
    {
        var client = new ScriptedClient(
            CallRound("SERVER_Control", """{"instance":"a","verb":"start"}"""), TextRound("ok"));

        var events = await DrainAsync(CreateAgent(client).RunStreamAsync(Turn()));

        _dispatched.Should().ContainSingle().Which.Name.Should().Be(new Tool("server_control"));
        events.First(e => e.Kind == AgentEventKind.ToolStart).ToolName.Should().Be(new Tool("server_control"));
        events.First(e => e.Kind == AgentEventKind.ToolResult).ToolIsError.Should().BeFalse();
        client.Sent[1].Single(m => m.ToolCalls is not null).ToolCalls!.Single().Name
            .Should().Be(new Tool("server_control"));
    }

    [Fact]
    public async Task Arguments_AreCoercedToTheSchemaBeforeTheyReachTheDispatcher()
    {
        var client = new ScriptedClient(
            CallRound("server_control",
                """{"instance":"a","verb":"start","port":"27015","force":"true","tags":"solo"}"""),
            TextRound("ok"));

        await DrainAsync(CreateAgent(client).RunStreamAsync(Turn()));

        _dispatched.Should().ContainSingle().Which.Arguments.GetRawText()
            .Should().Be("""{"instance":"a","verb":"start","port":27015,"force":true,"tags":["solo"]}""");
    }

    [Fact]
    public async Task RepairHappensOnTheBufferedPathToo()
    {
        var client = new ScriptedClient(
            CallRound("Server_Control", """{"instance":"a","verb":"stop","port":"7"}"""), TextRound("ok"));

        var result = await CreateAgent(client).RunAsync(Turn());

        result.IsSuccess.Should().BeTrue();
        var call = _dispatched.Should().ContainSingle().Subject;
        call.Name.Should().Be(new Tool("server_control"));
        call.GetInt("port").Should().Be(7);
        call.Arguments.GetProperty("port").ValueKind.Should().Be(JsonValueKind.Number);
    }

    // ── pictures a tool shows ───────────────────────────────────────────────────────────────────

    [Fact]
    public async Task APictureAToolHandsTheModel_ArrivesInAMessageAfterTheResults_AndIsNeverRecorded()
    {
        var client = new ScriptedClient(CallRound("list_servers", "{}"), TextRound("It is a kettle."));
        var agent = CreateAgent(client);
        var picture = new LlmImage("image/png", [1, 2, 3], "image img_1") { HiddenAs = "[hidden]" };
        _dispatcher.ExecuteAsync(Arg.Any<LlmToolCall>(), Arg.Any<CancellationToken>())
            .Returns(new ToolOutput("Shown: image img_1.", Images: [picture]));

        await DrainAsync(agent.RunStreamAsync(Turn()));

        var second = client.Sent[1];
        var tool = second.FindIndex(m => m.Role == LlmRole.Tool);
        var shown = second[tool + 1];
        shown.Role.Should().Be(LlmRole.User);
        shown.Images.Should().ContainSingle().Which.Should().Be(picture);
        shown.Content.Should().Contain("for this turn only");
        _store.Turns.Single().Tools.Single().Summary.Should().Be("Shown: image img_1.");
        _store.Turns.Single().UserPrompt.Should().Be("do the thing");
    }

    [Fact]
    public async Task ARoundWithNoPictures_AddsNoMessage()
    {
        var client = new ScriptedClient(CallRound("list_servers", "{}"), TextRound("ok"));

        await DrainAsync(CreateAgent(client).RunStreamAsync(Turn()));

        client.Sent[1].Where(m => m.Role == LlmRole.User).Should().ContainSingle("only the person's own message");
    }

    // ── refusals the model reads ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task AnUnknownTool_IsNotDispatched_AndTheModelIsToldWhichToolsExist()
    {
        var client = new ScriptedClient(CallRound("reboot_universe", "{}"), TextRound("sorry"));

        var events = await DrainAsync(CreateAgent(client).RunStreamAsync(Turn()));

        _dispatched.Should().BeEmpty();
        var result = events.Single(e => e.Kind == AgentEventKind.ToolResult);
        result.ToolIsError.Should().BeTrue();
        result.ToolSummary.Should().StartWith("Error: there is no tool called 'reboot_universe'")
            .And.Contain("server_control, list_servers");
        events[^1].Kind.Should().Be(AgentEventKind.Final);
        ToolMessages(client.Sent[1]).Single().Content.Should().Be(result.ToolSummary);
        _store.Turns.Single().Tools.Single().IsError.Should().BeTrue();
        _store.Turns.Single().Outcome.Should().Be(TurnOutcome.Ok);
    }

    [Fact]
    public async Task InputTheSchemaRejects_IsNotDispatched_AndTheResultSaysWhatToRewrite()
    {
        var client = new ScriptedClient(
            CallRound("server_control", """{"verb":"explode","port":"many","colour":"red"}"""),
            CallRound("server_control", """{"instance":"a","verb":"stop"}"""),
            TextRound("stopped"));

        var events = await DrainAsync(CreateAgent(client).RunStreamAsync(Turn()));

        var results = events.Where(e => e.Kind == AgentEventKind.ToolResult).ToList();
        results[0].ToolIsError.Should().BeTrue();
        results[0].ToolSummary.Should()
            .StartWith("Error: the 'server_control' tool was not run")
            .And.Contain("missing required property 'instance'")
            .And.Contain("'verb' must be one of \"start\", \"stop\" but is \"explode\"")
            .And.Contain("'port' must be an integer but is a string")
            .And.Contain("unknown property 'colour'")
            .And.Contain("Rewrite the input");
        // The rewritten call is dispatched, and the turn ends in a reply, never in a failure.
        results[1].ToolIsError.Should().BeFalse();
        _dispatched.Should().ContainSingle().Which.GetString("verb").Should().Be("stop");
        events[^1].Text.Should().Be("stopped");
    }

    [Fact]
    public async Task ARefusedCall_NeverReachesTheGate()
    {
        var client = new ScriptedClient(CallRound("nope", "{}"), TextRound("ok"));
        var gated = 0;

        await DrainAsync(CreateAgent(client).RunStreamAsync(Turn() with
        {
            Gate = _ =>
            {
                gated++;
                return ToolGate.Allow;
            },
        }));

        gated.Should().Be(0);
    }

    [Fact]
    public async Task ARefusalIsAResultOnTheBufferedPathToo_NotAFailure()
    {
        var client = new ScriptedClient(CallRound("nope", "{}"), TextRound("fine"));

        var result = await CreateAgent(client).RunAsync(Turn());

        result.IsSuccess.Should().BeTrue();
        result.Value!.Text.Should().Be("fine");
        _dispatched.Should().BeEmpty();
    }

    // ── repeated calls ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task TheThirdIdenticalCallInARow_IsRefusedNotDispatched()
    {
        // The arguments are written in a different order each time: they are the same call.
        var client = new ScriptedClient(
            CallRound("server_control", """{"instance":"a","verb":"start"}"""),
            CallRound("server_control", """{"verb":"start","instance":"a"}"""),
            CallRound("server_control", """{"instance":"a","verb":"start"}"""),
            TextRound("giving up"));

        var events = await DrainAsync(CreateAgent(client).RunStreamAsync(Turn()));

        _dispatched.Should().HaveCount(2);
        var results = events.Where(e => e.Kind == AgentEventKind.ToolResult).ToList();
        results.Select(r => r.ToolIsError).Should().Equal(false, false, true);
        results[2].ToolSummary.Should().StartWith("Error: the 'server_control' tool was already called")
            .And.Contain("not run");
        events[^1].Text.Should().Be("giving up");
    }

    [Fact]
    public async Task ADifferentCallInTheMiddle_ResetsTheCount()
    {
        var client = new ScriptedClient(
            CallRound("server_control", """{"instance":"a","verb":"start"}"""),
            CallRound("server_control", """{"instance":"a","verb":"start"}"""),
            CallRound("list_servers", "{}"),
            CallRound("server_control", """{"instance":"a","verb":"start"}"""),
            TextRound("done"));

        await DrainAsync(CreateAgent(client).RunStreamAsync(Turn()));

        _dispatched.Should().HaveCount(4);
    }

    [Fact]
    public async Task IdenticalCallsInOneRound_CountTowardsTheSameRun()
    {
        var call = new LlmToolCall(new Tool("list_servers"), Args("{}"));
        var client = new ScriptedClient(
            [new LlmStreamChunk(null, new[] { call, call, call }, false), new LlmStreamChunk(null, null, true)],
            TextRound("ok"));

        var result = await CreateAgent(client).RunAsync(Turn());

        result.IsSuccess.Should().BeTrue();
        _dispatched.Should().HaveCount(2);
    }

    // ── the iteration cap ───────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task AtTheCap_ALastStepWithNoTools_IsTheReply()
    {
        var client = new ScriptedClient(
            CallRound("list_servers", """{"a":1}"""),
            CallRound("list_servers", """{"a":2}"""),
            TextRound("Here is what I found."));

        var events = await DrainAsync(CreateAgent(client, maxIterations: 2).RunStreamAsync(Turn()));

        events[^1].Kind.Should().Be(AgentEventKind.Final);
        events[^1].Text.Should().Be("Here is what I found.");
        events.Where(e => e.Kind == AgentEventKind.Token).Select(e => e.Text)
            .Should().Equal("Here is what I found.");

        client.ToolsOffered.Should().HaveCount(3);
        client.ToolsOffered[0].Should().NotBeEmpty();
        client.ToolsOffered[1].Should().NotBeEmpty();
        client.ToolsOffered[2].Should().BeNullOrEmpty();
        client.Sent[2][^1].Should().Match<LlmMessage>(m =>
            m.Role == LlmRole.User && m.Content == new LlmAgentOptions().IterationLimitNote);

        var record = _store.Turns.Single();
        record.Outcome.Should().Be(TurnOutcome.CapHit);
        record.Final.Should().Be("Here is what I found.");
        record.Tools.Should().HaveCount(2);
    }

    [Fact]
    public async Task AtTheCap_TheBufferedAnswerIsTheSameReply()
    {
        var client = new ScriptedClient(
            CallRound("list_servers", """{"a":1}"""),
            TextRound("Partial answer."));

        var result = await CreateAgent(client, maxIterations: 1).RunAsync(Turn());

        result.IsSuccess.Should().BeTrue();
        result.Value!.Text.Should().Be("Partial answer.");
        client.ToolsOffered[^1].Should().BeNullOrEmpty();
    }

    [Fact]
    public async Task AtTheCap_WhenTheLastStepSaysNothing_TheCannedReplyStands()
    {
        var client = new ScriptedClient(CallRound("list_servers", """{"a":1}"""));

        var events = await DrainAsync(CreateAgent(client, maxIterations: 1).RunStreamAsync(Turn()));

        var canned = new LlmAgentOptions().IterationLimitReply;
        events[^1].Text.Should().Be(canned);
        events[^2].Should().Match<AgentEvent>(e => e.Kind == AgentEventKind.Token && e.Text == canned);
        _store.Turns.Single().Outcome.Should().Be(TurnOutcome.CapHit);
    }

    [Fact]
    public async Task AtTheCap_WhenTheLastStepFails_TheCannedReplyStands()
    {
        var client = new ScriptedClient(CallRound("list_servers", """{"a":1}"""))
        {
            ThrowAfterRounds = 1,
        };

        var result = await CreateAgent(client, maxIterations: 1).RunAsync(Turn());

        result.IsSuccess.Should().BeTrue();
        result.Value!.Text.Should().Be(new LlmAgentOptions().IterationLimitReply);
    }

    // ── truncation ──────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task AResultOverTheDefaultLimit_IsCutAtALineAndEndsWithTheFooter_WhileTheRecordKeepsAllOfIt()
    {
        var output = string.Join('\n', Enumerable.Range(1, 40).Select(i => $"line {i:00}"));
        var client = new ScriptedClient(CallRound("list_servers", "{}"), TextRound("ok"));
        var agent = CreateAgent(client, maxToolOutputChars: 50);
        _dispatcher.ExecuteAsync(Arg.Any<LlmToolCall>(), Arg.Any<CancellationToken>()).Returns(new ToolOutput(output));

        var events = await DrainAsync(agent.RunStreamAsync(Turn()));

        var shown = ToolMessages(client.Sent[1]).Single().Content;
        shown.Should().StartWith("line 01\nline 02").And.EndWith(
            "more characters not shown; ask the tool for the rest, e.g. with an offset]");
        var body = shown[..shown.IndexOf("\n[...", StringComparison.Ordinal)];
        body.Length.Should().BeLessThanOrEqualTo(50);
        body.Split('\n').Should().OnlyContain(line => line.StartsWith("line "));
        shown.Should().Contain($"[... {output.Length - body.Length} more characters");
        // The stream and the record carry the result whole.
        events.Single(e => e.Kind == AgentEventKind.ToolResult).ToolSummary.Should().Be(output);
        _store.Turns.Single().Tools.Single().Summary.Should().Be(output);
    }

    [Fact]
    public async Task AToolsOwnResultLimit_OverridesTheDefault()
    {
        var output = string.Join('\n', Enumerable.Range(1, 30).Select(i => $"row {i:00}"));
        var roomy = Listing with { ResultLimit = 10_000 };
        var tight = Control with { ResultLimit = 20 };
        var client = new ScriptedClient(
            CallRound("list_servers", "{}"),
            CallRound("server_control", """{"instance":"a","verb":"start"}"""),
            TextRound("ok"));
        var agent = CreateAgent(client, maxToolOutputChars: 30);
        _dispatcher.ExecuteAsync(Arg.Any<LlmToolCall>(), Arg.Any<CancellationToken>()).Returns(new ToolOutput(output));

        await DrainAsync(agent.RunStreamAsync(Turn(roomy, tight)));

        ToolMessages(client.Sent[1]).Single().Content.Should().Be(output);
        var cut = ToolMessages(client.Sent[2]).Last().Content;
        cut.Should().Contain("more characters not shown");
        cut[..cut.IndexOf("\n[...", StringComparison.Ordinal)].Length.Should().BeLessThanOrEqualTo(20);
    }

    // ── the error flag ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task ADispatcherFailure_CarriesIsError_OnTheEventAndTheRecord()
    {
        var client = new ScriptedClient(CallRound("list_servers", "{}"), TextRound("ok"));
        var agent = CreateAgent(client);
        _dispatcher.ExecuteAsync(Arg.Any<LlmToolCall>(), Arg.Any<CancellationToken>())
            .Returns(ToolOutput.Failure("the host is unreachable"));

        var events = await DrainAsync(agent.RunStreamAsync(Turn()));

        var result = events.Single(e => e.Kind == AgentEventKind.ToolResult);
        result.ToolIsError.Should().BeTrue();
        result.ToolSummary.Should().Be("Error: the host is unreachable");
        _store.Turns.Single().Tools.Single().IsError.Should().BeTrue();
    }

    [Fact]
    public async Task ASuccessfulCall_IsNotMarkedAsAnError()
    {
        var client = new ScriptedClient(CallRound("list_servers", "{}"), TextRound("ok"));

        var events = await DrainAsync(CreateAgent(client).RunStreamAsync(Turn()));

        events.Single(e => e.Kind == AgentEventKind.ToolResult).ToolIsError.Should().BeFalse();
        _store.Turns.Single().Tools.Single().IsError.Should().BeFalse();
    }

    [Fact]
    public async Task AGateRefusal_IsNotMarkedAsAnError()
    {
        var client = new ScriptedClient(CallRound("list_servers", "{}"), TextRound("ok"));

        var events = await DrainAsync(CreateAgent(client).RunStreamAsync(
            Turn() with { Gate = _ => ToolGate.Refuse("not today") }));

        var result = events.Single(e => e.Kind == AgentEventKind.ToolResult);
        result.ToolSummary.Should().Be("not today");
        result.ToolIsError.Should().BeFalse();
    }

    [Fact]
    public async Task TheRetryingDispatcher_MarksAGivenUpCallAsAnError()
    {
        var inner = Substitute.For<IToolDispatcher>();
        inner.ExecuteAsync(Arg.Any<LlmToolCall>(), Arg.Any<CancellationToken>())
            .Returns<Task<ToolOutput>>(_ => throw new InvalidOperationException("boom"));
        var retrying = new RetryingToolDispatcher(inner, maxRetries: 1, initialDelayMs: 0);

        var output = await retrying.ExecuteAsync(LlmToolCall.Create(new Tool("t")));

        output.IsError.Should().BeTrue();
        output.Summary.Should().StartWith("Error: the 't' tool failed: boom");
    }

    [Fact]
    public void AnErrorMessage_IsLedByErrorExactlyOnce()
    {
        ToolOutput.Failure("nope").Summary.Should().Be("Error: nope");
        ToolOutput.Failure("Error: nope").Summary.Should().Be("Error: nope");
        ((ToolOutput)"plain").IsError.Should().BeFalse();
    }

    /// <summary>
    /// A model that answers each call with the next scripted round and records what it was offered and
    /// sent. A call past the script yields an empty stream; <see cref="ThrowAfterRounds"/> makes the
    /// calls past that many rounds fail instead.
    /// </summary>
    private sealed class ScriptedClient(params LlmStreamChunk[][] rounds) : ILlmClient
    {
        private readonly Queue<LlmStreamChunk[]> _rounds = new(rounds);
        private int _calls;

        public List<IReadOnlyList<LlmToolDefinition>?> ToolsOffered { get; } = [];
        public List<List<LlmMessage>> Sent { get; } = [];
        public int? ThrowAfterRounds { get; init; }

        public Task<Result<LlmResponse>> ChatAsync(
            IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlmToolDefinition>? tools = null,
            LlmRequestOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("This fake only streams.");

        public async IAsyncEnumerable<LlmStreamChunk> ChatStreamAsync(
            IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlmToolDefinition>? tools = null,
            LlmRequestOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            ToolsOffered.Add(tools);
            Sent.Add([.. messages]);
            _calls++;
            await Task.Yield();

            if (ThrowAfterRounds is { } limit && _calls > limit)
                throw new InvalidOperationException("backend down");

            foreach (var chunk in _rounds.Count > 0 ? _rounds.Dequeue() : [])
                yield return chunk;
        }
    }
}
