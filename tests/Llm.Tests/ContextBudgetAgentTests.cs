using FluentAssertions;

using Microsoft.Extensions.Options;

using NSubstitute;

using TheKrystalShip.Llm.Agent;
using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Context;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Tests;

/// <summary>
/// The loop fits each request to the slot before sending it: before the turn's first request, between
/// tool rounds, and once more when the backend refuses a request as too large.
/// </summary>
public sealed class ContextBudgetAgentTests
{
    private const string Conversation = "web:abc";
    private const string Family = "tests-family";

    private readonly ILlmClient _llm = Substitute.For<ILlmClient>();
    private readonly IToolDispatcher _dispatcher = Substitute.For<IToolDispatcher>();
    private readonly TestConversationStore _store = new();
    private readonly List<List<LlmMessage>> _seen = [];
    private int _streams;
    private int _summaries;

    private LlmAgent Agent(int window, out TestContext context, ContextOptions? options = null)
    {
        var scheduler = TestScheduler.Over(_llm);
        context = new TestContext(scheduler, _store, window, options);
        _llm.ChatAsync(
                Arg.Any<IReadOnlyList<LlmMessage>>(), Arg.Any<IReadOnlyList<LlmToolDefinition>?>(),
                Arg.Any<LlmRequestOptions?>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                _summaries++;
                return Result.Success(LlmResponse.Text("## Objective\nA checkpoint."));
            });
        return context.Agent(
            scheduler, _dispatcher, _store,
            Options.Create(new LlmAgentOptions { MaxToolOutputChars = 10_000 }));
    }

    private void ScriptStreams(Func<int, IAsyncEnumerable<LlmStreamChunk>> script) =>
        _llm.ChatStreamAsync(
                Arg.Do<IReadOnlyList<LlmMessage>>(m => _seen.Add(m.ToList())),
                Arg.Any<IReadOnlyList<LlmToolDefinition>>(), Arg.Any<LlmRequestOptions?>(), Arg.Any<CancellationToken>())
            .Returns(_ => script(_streams++));

    private static IAsyncEnumerable<LlmStreamChunk> Reply(LlmResponse response) =>
        ResponseStream.Of(Result.Success(response));

    // The stream a backend gives when it answers 400 to a request larger than the slot.
    private static async IAsyncEnumerable<LlmStreamChunk> Refused(int? promptTokens = null)
    {
        await Task.Yield();
        var refusal = new ContextExceededException(promptTokens, 4000);
        if (refusal is not null)
            throw refusal;
        yield break;
    }

    private static LlmResponse Calls(string tool, string argument) =>
        new(null, [new LlmToolCall(new Tool(tool), ToolArguments.Of(("instance_name", argument)))]);

    private static AgentTurn Turn(string prompt = "do the thing") => new()
    {
        Plugin = TestTurns.Plugin,
        ConversationId = Conversation,
        UserPrompt = prompt,
        SystemPrompt = "system",
        Tools = TestTools.Permissive,
        PromptFamily = Family,
    };

    private async Task SeedHistoryAsync(int turns, int messageChars = 300)
    {
        for (var i = 0; i < turns; i++)
            await TestTurns.AppendAsync(_store, Conversation, $"question {i} " + new string('q', messageChars), $"answer {i} " + new string('a', messageChars));
    }

    private static async Task<List<AgentEvent>> DrainAsync(LlmAgent agent, AgentTurn turn)
    {
        var events = new List<AgentEvent>();
        await foreach (var e in agent.RunStreamAsync(turn))
            events.Add(e);
        return events;
    }

    public static TheoryData<int> Windows => new() { 8_192, 16_384, 65_536 };

    // Turns of messageChars per message, enough of them to be this share of the window's budget.
    private async Task SeedShareAsync(int window, double ofBudget, int messageChars)
    {
        var budget = window - (int)(window * new ContextOptions().ReserveFraction);
        var turnTokens = 2 * messageChars / 3.0;
        await SeedHistoryAsync((int)(budget * ofBudget / turnTokens) + 1, messageChars);
    }

    [Theory]
    [MemberData(nameof(Windows))]
    public async Task BeforeTheFirstRequest_AnOversizedHistory_IsFoldedAndTheRequestGoesOutSmall(int window)
    {
        await SeedShareAsync(window, 1.3, messageChars: window / 10);
        var turnsBefore = (await _store.GetHistoryAsync(TestTurns.Plugin, Conversation)).Count;
        var agent = Agent(window, out _);
        ScriptStreams(_ => Reply(LlmResponse.Text("Done.")));

        var events = await DrainAsync(agent, Turn());

        events[^1].Kind.Should().Be(AgentEventKind.Final);
        _summaries.Should().BeGreaterThan(0);
        _seen.Should().ContainSingle();
        var sent = _seen[0];
        sent[0].Content.Should().Be("system");
        sent[1].Content.Should().StartWith(CheckpointRecap.LeadIn).And.Contain("A checkpoint.");
        sent.Last().Content.Should().Be("do the thing");
        sent.Where(m => m.Role == LlmRole.User).Should().HaveCountLessThan(turnsBefore / 2);
        _store.Checkpoints.Should().ContainSingle();

        // The wait is announced before the request that follows it is sent.
        events.Select(e => e.Kind).Should().Contain(AgentEventKind.Compacting);
        events.Where(e => e.Kind == AgentEventKind.Compacting).Select(e => e.Text)
            .Should().Contain(CompactionStage.Summarizing);
        events.FindIndex(e => e.Kind == AgentEventKind.Compacting)
            .Should().BeLessThan(events.FindIndex(e => e.Kind == AgentEventKind.Final));
    }

    [Theory]
    [MemberData(nameof(Windows))]
    public async Task ARequestThatFits_SpendsNoModelCallOnCompaction(int window)
    {
        await SeedShareAsync(window, 0.3, messageChars: window / 10);
        var agent = Agent(window, out _);
        ScriptStreams(_ => Reply(LlmResponse.Text("Done.")));

        var events = await DrainAsync(agent, Turn());

        _summaries.Should().Be(0);
        _store.Checkpoints.Should().BeEmpty();
        events.Should().NotContain(e => e.Kind == AgentEventKind.Compacting);
    }

    [Fact]
    public async Task BetweenToolRounds_TheGrowingRequestIsCheckedAgain_AndOlderOutputsAreCleared()
    {
        _dispatcher.ExecuteAsync(Arg.Any<LlmToolCall>(), Arg.Any<CancellationToken>())
            .Returns(call => new ToolOutput(new string(call.Arg<LlmToolCall>().Arg("instance_name")![0], 2500)));
        // A tail of one round: the case watches older rounds give way as the request grows.
        var agent = Agent(window: 1500, out _, new ContextOptions { ProtectLastMessages = 2 });
        ScriptStreams(index => index switch
        {
            0 => Reply(Calls("tool_a", "a")),
            1 => Reply(Calls("tool_a", "b")),
            2 => Reply(Calls("tool_a", "c")),
            _ => Reply(LlmResponse.Text("Done.")),
        });

        var events = await DrainAsync(agent, Turn());

        events[^1].Kind.Should().Be(AgentEventKind.Final);
        string[] OutputsOf(int request) => _seen[request].Where(m => m.Role == LlmRole.Tool).Select(m => m.Content).ToArray();

        OutputsOf(1).Should().Equal(new string('a', 2500));
        OutputsOf(2).Should().HaveCount(2);
        OutputsOf(2)[0].Should().StartWith("[tool_a]").And.Contain(" chars result");
        OutputsOf(2)[1].Should().Be(new string('b', 2500));
        OutputsOf(3).Take(2).Should().OnlyContain(o => o.StartsWith("[tool_a]") && o.Contains(" chars result"));
        OutputsOf(3)[2].Should().Be(new string('c', 2500));
        _summaries.Should().Be(0, "there is no history to fold; clearing outputs was enough");
        events.Where(e => e.Kind == AgentEventKind.Compacting).Select(e => e.Text)
            .Should().NotBeEmpty().And.OnlyContain(stage => stage == CompactionStage.Clearing);
    }

    [Fact]
    public async Task AnOverflow_CompactsAndSendsTheRequestOnce_AndTheTurnSucceeds()
    {
        await SeedHistoryAsync(8);
        var agent = Agent(window: 4000, out _);
        ScriptStreams(index => index == 0 ? Refused(promptTokens: 4300) : Reply(LlmResponse.Text("Done.")));

        var events = await DrainAsync(agent, Turn());

        events[^1].Kind.Should().Be(AgentEventKind.Final);
        events[^1].Text.Should().Be("Done.");
        _streams.Should().Be(2);
        _summaries.Should().BeGreaterThan(0);
        _store.Checkpoints.Should().ContainSingle();
        _seen[1].Count.Should().BeLessThan(_seen[0].Count);
        _seen[1][1].Content.Should().StartWith(CheckpointRecap.LeadIn);
    }

    [Fact]
    public async Task AnOverflowThatPersists_FailsAfterOneRetry_WithoutCompactingAgain()
    {
        await SeedHistoryAsync(8);
        var agent = Agent(window: 4000, out _);
        ScriptStreams(_ => Refused());

        var events = await DrainAsync(agent, Turn());

        events[^1].Kind.Should().Be(AgentEventKind.Error);
        events[^1].ErrorMessage.Should().Be(ContextExceededException.UserMessage);
        _streams.Should().Be(2);
        _store.Checkpoints.Should().ContainSingle("the second refusal does not compact again");
    }

    [Fact]
    public async Task AnOverflow_WithNothingToReduce_FailsWithoutARetry()
    {
        var agent = Agent(window: 4000, out _);
        ScriptStreams(_ => Refused());

        var events = await DrainAsync(agent, Turn());

        events[^1].Kind.Should().Be(AgentEventKind.Error);
        _streams.Should().Be(1);
        _summaries.Should().Be(0);
    }

    [Fact]
    public async Task TheBackendsReportedPromptSize_TeachesTheEstimate_ForTheTurnsFamily()
    {
        var agent = Agent(window: 16_384, out var context);
        ScriptStreams(_ => Reply(new LlmResponse("Done.", [], new LlmUsage(PromptTokens: 150,ResponseTokens: 5, ContextWindow: 16_384))));

        await DrainAsync(agent, Turn());

        context.Calibration.CharsPerToken(Family).Should().NotBe(3.0);
        context.Calibration.CharsPerToken("another-family").Should().Be(3.0);
    }

    [Fact]
    public async Task AnOverflowRefusal_CarriesItsPromptSizeIntoTheEstimate()
    {
        var agent = Agent(window: 4000, out var context);
        ScriptStreams(_ => Refused(promptTokens: 200));

        await DrainAsync(agent, Turn());

        context.Calibration.CharsPerToken(Family).Should().NotBe(3.0);
    }

    [Fact]
    public async Task ATurnThatStaysOverItsBudget_IsLoggedOnce()
    {
        const int window = 8_192;
        var log = new CapturingLogger<LlmAgent>();
        var scheduler = TestScheduler.Over(_llm);
        var agent = new TestContext(scheduler, _store, window).Agent(
            scheduler, _dispatcher, _store, Options.Create(new LlmAgentOptions { MaxToolOutputChars = 100_000 }), log);
        var read = 0;
        _dispatcher.ExecuteAsync(Arg.Any<LlmToolCall>(), Arg.Any<CancellationToken>())
            .Returns(_ => new ToolOutput($"{read++} " + new string('x', window * 2)));
        ScriptStreams(n => Reply(n < 4 ? Calls("get_status", $"server-{n}") : LlmResponse.Text("Done.")));

        await DrainAsync(agent, Turn());

        log.Entries.Where(e => e.Message.Contains("over its budget", StringComparison.Ordinal)).Should().ContainSingle()
            .Which.Message.Should().Contain("of its").And.Contain(Conversation);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASummaryPreparedAhead_ExtendsTheTurnsLastRequest_OnlyWhenSetTo(bool onPrefix)
    {
        const int window = 8_192;
        await SeedShareAsync(window, 0.85, messageChars: window / 10);
        var agent = Agent(window, out _, new ContextOptions { SummaryOnPrefix = onPrefix });
        var asked = new TaskCompletionSource<IReadOnlyList<LlmMessage>>(TaskCreationOptions.RunContinuationsAsynchronously);
        _llm.ChatAsync(
                Arg.Any<IReadOnlyList<LlmMessage>>(), Arg.Any<IReadOnlyList<LlmToolDefinition>?>(),
                Arg.Any<LlmRequestOptions?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                asked.TrySetResult(call.Arg<IReadOnlyList<LlmMessage>>().ToList());
                return Result.Success(LlmResponse.Text("## Objective\nA checkpoint."));
            });
        ScriptStreams(_ => Reply(LlmResponse.Text("Done.") with { Usage = new LlmUsage((int)(window * 0.75), 5, window) }));

        await DrainAsync(agent, Turn());
        var request = await asked.Task.WaitAsync(TimeSpan.FromSeconds(30));

        if (onPrefix)
        {
            request.Take(_seen[0].Count).Should().Equal(_seen[0]);
            request[_seen[0].Count].Content.Should().Be("Done.");
            request.Should().HaveCount(_seen[0].Count + 2);
        }
        else
        {
            request.Should().HaveCount(2);
            request[0].Content.Should().Be(ConversationCompactor.SummarizerPrompt);
        }
    }
}
