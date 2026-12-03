using FluentAssertions;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using NSubstitute;

using TheKrystalShip.Llm.Agent;
using TheKrystalShip.Llm.Context;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

using Xunit;

namespace TheKrystalShip.Llm.Tests;

/// <summary>
/// The context fitter decides from the backend's exact count when it has a counter, and the agent checks its count of a
/// request against what the backend reports for it.
/// </summary>
public sealed class ExactTokenCountTests
{
    private const string Conversation = "web:exact";
    private const string Family = "tests-family";

    /// <summary>A counter that reads a request as one token per <c>CharactersPerToken</c> characters of its messages.</summary>
    private sealed class Counter(double charactersPerToken) : ILlmTokenCounter
    {
        public List<TokenCountRequest> Asked { get; } = [];

        public int? Fixed { get; init; }

        public Task<TokenCount?> CountAsync(TokenCountRequest request, CancellationToken cancellationToken = default)
        {
            Asked.Add(request);
            var total = Fixed ?? (int)Math.Ceiling(request.Messages.Sum(m => m.Content.Length) / charactersPerToken);
            return Task.FromResult<TokenCount?>(new TokenCount(total, [], [], []));
        }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    private readonly TestConversationStore _store = new();
    private readonly ContextOptions _options = new() { ProtectLastMessages = 2 };

    private ContextFitter FitterOver(ILlmTokenCounter counter, int window = 8_192) =>
        new TestContext(Substitute.For<IBackendScheduler>(), _store, window, _options, counter).Fitter;

    private static ContextFitRequest Request(List<LlmMessage> messages) => new()
    {
        Plugin = TestTurns.Plugin,
        ConversationId = Conversation,
        Family = Family,
        Messages = messages,
        TurnStart = 1,
        AllowSummary = false,
    };

    private static List<LlmMessage> RoundsOf(int rounds, int outputChars)
    {
        var messages = new List<LlmMessage> { LlmMessage.System("system"), LlmMessage.User("do the thing") };
        for (var i = 0; i < rounds; i++)
            messages.AddRange(TestTurns.Round("tool_a", new string((char)('a' + i), outputChars), $"call_{i}"));
        return messages;
    }

    [Fact]
    public async Task A_request_the_estimate_says_fits_is_cleared_when_the_exact_count_says_it_does_not()
    {
        // 4 x 2 000 characters: about 2 700 tokens at the estimate's three characters a token, 8 000 counted one by one.
        var counter = new Counter(charactersPerToken: 1);
        var messages = RoundsOf(4, 2_000);

        var clearing = await FitterOver(counter).ClearAsync(Request(messages));

        clearing.Cleared.Should().BeGreaterThan(0);
        clearing.Estimate.Should().Be((int)Math.Ceiling(messages.Sum(m => m.Content.Length) / 1.0), "the figure is the counter's for the request as cleared");
        clearing.Estimate.Should().BeLessThanOrEqualTo(clearing.Budget);
    }

    [Fact]
    public async Task A_request_the_estimate_says_overflows_is_left_whole_when_the_exact_count_says_it_fits()
    {
        // 4 x 8 000 characters: 10 700 tokens at the estimate, 3 200 counted.
        var counter = new Counter(charactersPerToken: 10);
        var messages = RoundsOf(4, 8_000);
        var before = messages.Select(m => m.Content).ToList();

        var clearing = await FitterOver(counter).ClearAsync(Request(messages));

        clearing.Cleared.Should().Be(0);
        messages.Select(m => m.Content).Should().Equal(before);
        clearing.Estimate.Should().Be((int)Math.Ceiling(before.Sum(c => c.Length) / 10.0));
    }

    [Fact]
    public async Task A_request_that_fits_costs_one_count_of_its_total()
    {
        var counter = new Counter(charactersPerToken: 10);

        await FitterOver(counter).ClearAsync(Request(RoundsOf(2, 500)));

        counter.Asked.Should().ContainSingle();
        counter.Asked[0].Itemized.Should().BeFalse("the fitter decides from the total, which a backend answers cheaply");
    }

    [Fact]
    public async Task Reasoning_reaches_the_counter_as_the_request_has_it()
    {
        var counter = new Counter(charactersPerToken: 10);
        var request = Request(RoundsOf(1, 100)) with { Think = true };

        await FitterOver(counter).ClearAsync(request);

        counter.Asked.Single().Options!.Think.Should().BeTrue();
    }

    private (LlmAgent Agent, TestContext Context, CapturingLogger<LlmAgent> Log) AgentAnswering(int promptTokens, Counter counter)
    {
        var llm = Substitute.For<ILlmClient>();
        var scheduler = TestScheduler.Over(llm);
        var log = new CapturingLogger<LlmAgent>();
        var context = new TestContext(scheduler, _store, 1_000_000, counter: counter);
        llm.ChatStreamAsync(
                Arg.Any<IReadOnlyList<LlmMessage>>(), Arg.Any<IReadOnlyList<LlmToolDefinition>>(),
                Arg.Any<LlmRequestOptions?>(), Arg.Any<CancellationToken>())
            .Returns(_ => ResponseStream.Of(Result.Success(
                new LlmResponse("Paris.", [], new LlmUsage(promptTokens, 4, 1_000_000)))));
        var agent = context.Agent(scheduler, Substitute.For<IToolDispatcher>(), _store, Options.Create(new LlmAgentOptions()), log);
        return (agent, context, log);
    }

    private static AgentTurn Turn() => new()
    {
        Plugin = TestTurns.Plugin,
        ConversationId = Conversation,
        UserPrompt = "what is the capital of France",
        SystemPrompt = "system",
        Tools = TestTools.Permissive,
        PromptFamily = Family,
    };

    private static async Task DrainAsync(LlmAgent agent)
    {
        await foreach (var _ in agent.RunStreamAsync(Turn()))
        {
        }
    }

    [Fact]
    public async Task A_count_that_differs_from_the_backends_is_a_warning_with_both_figures()
    {
        var (agent, _, log) = AgentAnswering(promptTokens: 1_300, new Counter(1) { Fixed = 1_234 });

        await DrainAsync(agent);

        log.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning)
            .Which.Message.Should().Contain("1234").And.Contain("1300");
    }

    [Fact]
    public async Task The_request_just_sent_is_counted_as_the_backend_read_it_and_compared_with_what_it_reports()
    {
        var counter = new Counter(1) { Fixed = 1_234 };
        var (agent, _, log) = AgentAnswering(promptTokens: 1_300, counter);

        await DrainAsync(agent);

        counter.Asked.Should().Contain(r => r.Basis == TokenCountBasis.Sent, "a backend that kept the conversation reads what it holds");
        log.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning, "no figure is exempt from the comparison");
    }

    [Fact]
    public async Task A_count_that_equals_the_backends_is_silent_and_teaches_the_estimate_nothing()
    {
        var (agent, context, log) = AgentAnswering(promptTokens: 1_234, new Counter(1) { Fixed = 1_234 });
        var before = context.Calibration.CharsPerToken(Family);

        await DrainAsync(agent);

        log.Entries.Should().NotContain(e => e.Level == LogLevel.Warning);
        context.Calibration.CharsPerToken(Family).Should().Be(before, "the estimate stands only for a backend that cannot count");
    }

    [Fact]
    public async Task A_backend_without_a_counter_still_teaches_the_estimate()
    {
        var llm = Substitute.For<ILlmClient>();
        llm.ChatStreamAsync(
                Arg.Any<IReadOnlyList<LlmMessage>>(), Arg.Any<IReadOnlyList<LlmToolDefinition>>(),
                Arg.Any<LlmRequestOptions?>(), Arg.Any<CancellationToken>())
            .Returns(_ => ResponseStream.Of(Result.Success(new LlmResponse("Paris.", [], new LlmUsage(400, 4, 1_000_000)))));
        var scheduler = TestScheduler.Over(llm);
        var context = new TestContext(scheduler, _store, 1_000_000);
        var agent = context.Agent(scheduler, Substitute.For<IToolDispatcher>(), _store, Options.Create(new LlmAgentOptions()));
        var before = context.Calibration.CharsPerToken(Family);

        await DrainAsync(agent);

        context.Calibration.CharsPerToken(Family).Should().NotBe(before);
    }
}
