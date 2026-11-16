using FluentAssertions;

using Microsoft.Extensions.Options;

using NSubstitute;

using TheKrystalShip.Llm.Context;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Tests;

/// <summary>
/// Every threshold is a share of the window the backend reports, so the same behaviour holds at any
/// slot size. Each test sizes its content from the window and runs at three windows.
/// </summary>
public sealed class ContextScalingTests
{
    private const string Conversation = "web:abc";
    private const string Family = "tests-family";
    private const double CharsPerToken = 3.0;

    private readonly ILlmClient _llm = Substitute.For<ILlmClient>();
    private readonly TestConversationStore _store = new();
    private int _summaries;
    // A tail of one round: the cases watch older rounds give way.
    private readonly ContextOptions _options = new() { ProtectLastMessages = 2 };

    public static TheoryData<int> Windows => new() { 8_192, 16_384, 65_536 };

    private TestContext Context(int window)
    {
        _llm.ChatAsync(
                Arg.Any<IReadOnlyList<LlmMessage>>(), Arg.Any<IReadOnlyList<LlmToolDefinition>?>(),
                Arg.Any<LlmRequestOptions?>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                _summaries++;
                return Result.Success(LlmResponse.Text("## Objective\nA checkpoint."));
            });
        return new TestContext(TestScheduler.Over(_llm), _store, window, _options);
    }

    // A string of about this many tokens at the default ratio.
    private static string Tokens(int tokens) => new('x', (int)(tokens * CharsPerToken));

    private async Task SeedAsync(int turns, int tokensPerTurn)
    {
        // A turn projects to its prompt and reply, so each carries half the tokens.
        for (var i = 0; i < turns; i++)
            await TestTurns.AppendAsync(_store, Conversation, $"q{i} " + Tokens(tokensPerTurn / 2), $"a{i} " + Tokens(tokensPerTurn / 2));
    }

    private ContextFitRequest Request(List<LlmMessage> messages, int turnStart) => new()
    {
        Plugin = TestTurns.Plugin,
        ConversationId = Conversation,
        Family = Family,
        Messages = messages,
        TurnStart = turnStart,
    };

    [Theory]
    [MemberData(nameof(Windows))]
    public async Task Stage1_ClearsOldestOutputsFirst_AtAnyWindow(int window)
    {
        var context = Context(window);
        var budget = window - (int)(window * _options.ReserveFraction);
        // Four rounds of a fifth of the budget each, plus the rest: over budget by a little.
        var output = Tokens((int)(budget * 0.27));
        var messages = new List<LlmMessage> { LlmMessage.System("system"), LlmMessage.User("go") };
        for (var i = 0; i < 4; i++)
            messages.AddRange(TestTurns.Round("get_status", output + i, $"call_{i}"));

        var fit = await context.Fitter.FitAsync(Request(messages, 1));

        var outputs = messages.Where(m => m.Role == LlmRole.Tool).Select(m => m.Content).ToList();
        fit.ClearedOutputs.Should().BeGreaterThan(0);
        outputs.Take(fit.ClearedOutputs).Should().OnlyContain(o => o.StartsWith("[get_status]") && o.Contains(" chars result"));
        outputs.Skip(fit.ClearedOutputs).Should().OnlyContain(o => !o.Contains(" chars result"));
        outputs[^1].Should().Be(output + 3, "the latest round stays whole");
        fit.Fits.Should().BeTrue();
        _summaries.Should().Be(0);
    }

    [Theory]
    [MemberData(nameof(Windows))]
    public async Task Stage2_FoldsAnOversizedHistory_AndKeepsATailWithinAFifthOfTheWindow(int window)
    {
        var context = Context(window);
        var budget = window - (int)(window * _options.ReserveFraction);
        const int perTurn = 400;
        await SeedAsync(turns: (int)(budget * 1.2 / perTurn) + 1, tokensPerTurn: perTurn);
        var messages = new List<LlmMessage> { LlmMessage.System("system") };
        messages.AddRange(await _store.GetModelContextAsync(TestTurns.Plugin, Conversation));
        var turnStart = messages.Count;
        messages.Add(LlmMessage.User("now"));

        var fit = await context.Fitter.FitAsync(Request(messages, turnStart));

        fit.Summarized.Should().BeTrue();
        fit.Fits.Should().BeTrue();
        var tail = messages.Skip(2).Take(fit.TurnStart - 2).ToList();
        tail.Should().NotBeEmpty();
        context.Calibration.Estimate(Family, tail, null).Should().BeLessThanOrEqualTo((int)(window * _options.TailFraction));
        TestTurns.CallsAreNeverSeparatedFromResults(messages).Should().BeTrue();
    }

    [Theory]
    [MemberData(nameof(Windows))]
    public async Task AHistoryThatFits_IsNeverFolded_AtAnyWindow(int window)
    {
        var context = Context(window);
        var budget = window - (int)(window * _options.ReserveFraction);
        await SeedAsync(turns: 4, tokensPerTurn: (int)(budget * 0.8 / 4));
        var messages = new List<LlmMessage> { LlmMessage.System("system") };
        messages.AddRange(await _store.GetModelContextAsync(TestTurns.Plugin, Conversation));
        var turnStart = messages.Count;
        messages.Add(LlmMessage.User("now"));

        var fit = await context.Fitter.FitAsync(Request(messages, turnStart));

        fit.Changed.Should().BeFalse();
        _summaries.Should().Be(0);
    }

    [Theory]
    [MemberData(nameof(Windows))]
    public async Task TheSummarizerRequest_FitsTheWindow_AndItsReplyIsAShareOfIt(int window)
    {
        var context = Context(window);
        var requests = new List<(IReadOnlyList<LlmMessage> Messages, LlmRequestOptions? Options)>();
        _llm.ChatAsync(
                Arg.Any<IReadOnlyList<LlmMessage>>(), Arg.Any<IReadOnlyList<LlmToolDefinition>?>(),
                Arg.Any<LlmRequestOptions?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                requests.Add((call.ArgAt<IReadOnlyList<LlmMessage>>(0).ToList(), call.ArgAt<LlmRequestOptions?>(2)));
                return Result.Success(LlmResponse.Text("## Objective\nA checkpoint."));
            });
        await SeedAsync(turns: (int)(window * 2.0 / 400), tokensPerTurn: 400);

        var result = await context.Compactor.CompactAsync(TestTurns.Plugin, Conversation, Family);

        result.Value!.Compacted.Should().BeTrue();
        requests.Should().NotBeEmpty();
        foreach (var request in requests)
        {
            context.Calibration.Estimate(Family, request.Messages, null).Should().BeLessThan(window);
            request.Options!.MaxTokens.Should().Be((int)(window * _options.SummaryFraction));
        }
    }

    [Theory]
    [MemberData(nameof(Windows))]
    public async Task TheVerbatimTail_ScalesWithTheWindow(int window)
    {
        var context = Context(window);
        const int perTurn = 300;
        await SeedAsync(turns: (int)(window / 150.0), tokensPerTurn: perTurn);
        var tailTokens = (int)(window * _options.TailFraction);

        var result = await context.Compactor.CompactAsync(TestTurns.Plugin, Conversation, Family, tailTokens);

        result.Value!.Compacted.Should().BeTrue();
        var kept = (await _store.GetModelContextAsync(TestTurns.Plugin, Conversation)).Count(m => m.Role == LlmRole.User);
        kept.Should().BeGreaterThan(0);
        (kept * perTurn).Should().BeLessThanOrEqualTo((int)(tailTokens * 1.1));
    }
}
