using FluentAssertions;

using NSubstitute;

using TheKrystalShip.Llm.Context;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Tests;

/// <summary>
/// Stage 1 clears old tool outputs without a model call; stage 2 writes a checkpoint only when that is
/// not enough. Every size is a share of the window under test, which is run at three sizes: the
/// thresholds are proportions, so the behaviour must not depend on the window.
/// </summary>
public sealed class ContextFitterTests
{
    private const string Conversation = "web:abc";
    private const string Family = "tests-family";
    private const double CharsPerToken = 3.0;

    private readonly TestConversationStore _store = new();
    private readonly IConversationCompactor _compactor = Substitute.For<IConversationCompactor>();
    // A short protected tail: these cases watch the clearing order, and Hermes's twenty messages would spare them all.
    private readonly ContextOptions _options = new() { ProtectLastMessages = 2 };

    private static bool Cleared(string output) => output.StartsWith('[') && output.Contains(" chars result", StringComparison.Ordinal);

    public static TheoryData<int> Windows => new() { 8_192, 16_384, 65_536 };

    private readonly FixedImages _images = new(new ImageInput(true, 1800));

    private ContextFitter Create(int window) => new(
        new FixedWindow(window), _images, new TokenCalibration(Microsoft.Extensions.Options.Options.Create(_options)),
        new TheKrystalShip.Llm.Backends.NoTokenCounter(), _store, _compactor, Microsoft.Extensions.Options.Options.Create(_options),
        Microsoft.Extensions.Logging.Abstractions.NullLogger<ContextFitter>.Instance);

    private int Budget(int window) => window - (int)(window * _options.ReserveFraction);

    // A string of about this share of the window's budget, in tokens at the default ratio.
    private string Share(int window, double ofBudget, char c = 'x') =>
        new(c, (int)(Budget(window) * ofBudget * CharsPerToken));

    private ContextFitRequest Request(List<LlmMessage> messages, int turnStart = 1, bool overflowed = false) => new()
    {
        Plugin = TestTurns.Plugin,
        ConversationId = Conversation,
        Family = Family,
        Messages = messages,
        TurnStart = turnStart,
        Overflowed = overflowed,
    };

    private static List<LlmMessage> Rounds(params (string Tool, string Output)[] rounds)
    {
        var messages = new List<LlmMessage> { LlmMessage.System("system"), LlmMessage.User("do the thing") };
        for (var i = 0; i < rounds.Length; i++)
            messages.AddRange(TestTurns.Round(rounds[i].Tool, rounds[i].Output, $"call_{i}"));
        return messages;
    }

    private static List<string> Outputs(List<LlmMessage> messages) =>
        messages.Where(m => m.Role == LlmRole.Tool).Select(m => m.Content).ToList();

    [Theory]
    [MemberData(nameof(Windows))]
    public async Task UnderBudget_ChangesNothing_AndSpendsNoModelCall(int window)
    {
        var messages = Rounds(("get_status", Share(window, 0.2, 'a')), ("get_status", Share(window, 0.2, 'b')));

        var fit = await Create(window).FitAsync(Request(messages));

        fit.Fits.Should().BeTrue();
        fit.Changed.Should().BeFalse();
        Outputs(messages).Select(o => o.Length).Should().Equal(Share(window, 0.2).Length, Share(window, 0.2).Length);
        await _compactor.DidNotReceiveWithAnyArgs().CompactAsync(default!, default!, default!, default, default);
    }

    [Theory]
    [MemberData(nameof(Windows))]
    public async Task Stage1_ClearsTheOldestOutputsFirst_DownToTheMark(int window)
    {
        var messages = Rounds([.. "abcde".Select(c => ("get_status", Share(window, 0.24, c)))]);

        var fit = await Create(window).FitAsync(Request(messages));

        // One cleared would do for the budget; the mark, three fifths of it, takes three.
        Outputs(messages).Select(Cleared).Should().Equal(true, true, true, false, false);
        fit.ClearedOutputs.Should().Be(3);
        fit.EstimatedTokens.Should().BeLessThanOrEqualTo((int)(Budget(window) * _options.ClearToFraction));
        fit.Summarized.Should().BeFalse();
        await _compactor.DidNotReceiveWithAnyArgs().CompactAsync(default!, default!, default!, default, default);
    }

    [Theory]
    [MemberData(nameof(Windows))]
    public async Task Stage1_WithTheMarkAtTheBudget_StopsOnceUnderBudget(int window)
    {
        _options.ClearToFraction = 1;
        var messages = Rounds(
            ("get_status", Share(window, 0.4, 'a')),
            ("get_status", Share(window, 0.4, 'b')),
            ("get_status", Share(window, 0.4, 'c')));

        var fit = await Create(window).FitAsync(Request(messages));

        var outputs = Outputs(messages);
        outputs[0].Should().Match(o => Cleared(o));
        outputs[1].Should().Be(Share(window, 0.4, 'b'));
        outputs[2].Should().Be(Share(window, 0.4, 'c'));
        fit.ClearedOutputs.Should().Be(1);
        fit.Fits.Should().BeTrue();
        fit.Summarized.Should().BeFalse();
        await _compactor.DidNotReceiveWithAnyArgs().CompactAsync(default!, default!, default!, default, default);
    }

    [Theory]
    [MemberData(nameof(Windows))]
    public async Task Stage1_KeepsTheLatestRoundWhole_EvenWhenItAloneIsTooBig(int window)
    {
        var messages = Rounds(("get_status", Share(window, 0.2, 'a')), ("get_status", Share(window, 1.5, 'b')));

        var fit = await Create(window).FitAsync(Request(messages));

        var outputs = Outputs(messages);
        outputs[0].Should().Match(o => Cleared(o));
        outputs[1].Should().Be(Share(window, 1.5, 'b'));
        fit.Fits.Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(Windows))]
    public async Task Stage1_KeepsAllOfTheLatestRoundsParallelOutputs(int window)
    {
        var messages = new List<LlmMessage> { LlmMessage.System("system"), LlmMessage.User("go") };
        messages.AddRange(TestTurns.Round("get_status", Share(window, 0.6, 'a'), "call_0"));
        messages.Add(LlmMessage.AssistantToolCalls(
        [
            new LlmToolCall(new Tool("get_status"), ToolArguments.Of(("instance_name", "x")), "call_1"),
            new LlmToolCall(new Tool("get_status"), ToolArguments.Of(("instance_name", "y")), "call_2"),
        ]));
        messages.Add(LlmMessage.Tool(new Tool("get_status"), Share(window, 0.3, 'b'), "call_1"));
        messages.Add(LlmMessage.Tool(new Tool("get_status"), Share(window, 0.3, 'c'), "call_2"));
        _options.ProtectLastMessages = 3;

        await Create(window).FitAsync(Request(messages));

        var outputs = Outputs(messages);
        outputs[0].Should().Match(o => Cleared(o));
        outputs[1].Should().Be(Share(window, 0.3, 'b'));
        outputs[2].Should().Be(Share(window, 0.3, 'c'));
    }

    [Theory]
    [MemberData(nameof(Windows))]
    public async Task Stage1_NeverClearsASkillBody(int window)
    {
        var messages = Rounds(
            (ModelContextProjection.SkillTool.Name, Share(window, 0.5, 's')),
            ("get_status", Share(window, 0.5, 'a')),
            ("get_status", Share(window, 0.5, 'b')));

        await Create(window).FitAsync(Request(messages));

        var outputs = Outputs(messages);
        outputs[0].Should().Be(Share(window, 0.5, 's'));
        outputs[1].Should().Match(o => Cleared(o));
        outputs[2].Should().Be(Share(window, 0.5, 'b'));
    }

    [Theory]
    [MemberData(nameof(Windows))]
    public async Task Stage2_IsNotReached_WhenThereIsNoHistoryToFold(int window)
    {
        var messages = Rounds(("get_status", Share(window, 0.5, 'a')), ("get_status", Share(window, 1.5, 'b')));

        var fit = await Create(window).FitAsync(Request(messages, turnStart: 1));

        fit.Summarized.Should().BeFalse();
        await _compactor.DidNotReceiveWithAnyArgs().CompactAsync(default!, default!, default!, default, default);
    }

    [Theory]
    [MemberData(nameof(Windows))]
    public async Task Stage2_RunsWhenStage1IsNotEnough_WithATailOfAFifthOfTheWindow(int window)
    {
        var tail = (int)(window * _options.TailFraction);
        _compactor.CompactAsync(TestTurns.Plugin, Conversation, Family, tail, Arg.Any<CancellationToken>())
            .Returns(Result.Success(CompactionOutcome.Nothing()));
        var messages = new List<LlmMessage> { LlmMessage.System("system") };
        for (var i = 0; i < 6; i++)
        {
            messages.Add(LlmMessage.User(Share(window, 1.3 / 12, 'u')));
            messages.Add(LlmMessage.Assistant(Share(window, 1.3 / 12, 'r')));
        }

        var turnStart = messages.Count;
        messages.Add(LlmMessage.User("now"));

        var fit = await Create(window).FitAsync(Request(messages, turnStart));

        await _compactor.Received(1).CompactAsync(TestTurns.Plugin, Conversation, Family, tail, Arg.Any<CancellationToken>());
        fit.Summarized.Should().BeFalse();
        fit.SummaryFailed.Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(Windows))]
    public async Task Stage2_IsNotRun_WhenStage1IsEnough_EvenWithHistory(int window)
    {
        var messages = new List<LlmMessage> { LlmMessage.System("system"), LlmMessage.User(Share(window, 0.1, 'h')) };
        var turnStart = messages.Count;
        messages.Add(LlmMessage.User("now"));
        messages.AddRange(TestTurns.Round("get_status", Share(window, 0.5, 'a'), "call_0"));
        messages.AddRange(TestTurns.Round("get_status", Share(window, 0.5, 'b'), "call_1"));

        var fit = await Create(window).FitAsync(Request(messages, turnStart));

        fit.ClearedOutputs.Should().Be(1);
        fit.Summarized.Should().BeFalse();
        await _compactor.DidNotReceiveWithAnyArgs().CompactAsync(default!, default!, default!, default, default);
    }

    [Theory]
    [MemberData(nameof(Windows))]
    public async Task Stage2_KeepsWhatStandsBeforeTheConversation_AndRebuildsTheHistoryAfterIt(int window)
    {
        var tail = (int)(window * _options.TailFraction);
        var messageChars = window / 10;
        var turnTokens = 2 * messageChars / CharsPerToken;
        for (var i = 0; i < (int)(Budget(window) * 1.3 / turnTokens) + 1; i++)
            await TestTurns.AppendAsync(_store, Conversation, "q" + new string('u', messageChars), "a" + new string('r', messageChars));
        _compactor.CompactAsync(TestTurns.Plugin, Conversation, Family, tail, Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                await _store.AddCheckpointAsync(TestTurns.Plugin, Conversation, "## Objective\nSummary.");
                return Result.Success(CompactionOutcome.Done(12, "## Objective\nSummary."));
            });

        var messages = new List<LlmMessage> { LlmMessage.System("system"), LlmMessage.System("<person>\n- Name: Heisen\n</person>") };
        messages.AddRange(await _store.GetModelContextAsync(TestTurns.Plugin, Conversation));
        var turnStart = messages.Count;
        messages.Add(LlmMessage.User("now"));

        var fit = await Create(window).FitAsync(Request(messages, turnStart));

        fit.Summarized.Should().BeTrue();
        messages.Take(2).Select(m => m.Content).Should().Equal("system", "<person>\n- Name: Heisen\n</person>");
        messages[2].Content.Should().Contain("## Objective");
        fit.TurnStart.Should().Be(3);
        messages.Skip(fit.TurnStart).Select(m => m.Content).Should().Equal("now");
    }

    [Theory]
    [MemberData(nameof(Windows))]
    public async Task Stage2_RebuildsTheHistory_AndLeavesTheTurnsOwnMessagesAlone(int window)
    {
        var tail = (int)(window * _options.TailFraction);
        var messageChars = window / 10;
        var turnTokens = 2 * messageChars / CharsPerToken;
        for (var i = 0; i < (int)(Budget(window) * 1.3 / turnTokens) + 1; i++)
            await TestTurns.AppendAsync(_store, Conversation, "q" + new string('u', messageChars), "a" + new string('r', messageChars));
        _compactor.CompactAsync(TestTurns.Plugin, Conversation, Family, tail, Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                await _store.AddCheckpointAsync(TestTurns.Plugin, Conversation, "## Objective\nSummary.");
                return Result.Success(CompactionOutcome.Done(12, "## Objective\nSummary."));
            });

        var messages = new List<LlmMessage> { LlmMessage.System("system") };
        messages.AddRange(await _store.GetModelContextAsync(TestTurns.Plugin, Conversation));
        var turnStart = messages.Count;
        messages.Add(LlmMessage.User("now"));
        messages.AddRange(TestTurns.Round("get_status", "fresh output", "call_0"));

        var fit = await Create(window).FitAsync(Request(messages, turnStart));

        fit.Summarized.Should().BeTrue();
        fit.Fits.Should().BeTrue();
        messages[0].Content.Should().Be("system");
        messages[1].Content.Should().Contain("## Objective").And.Contain(CheckpointRecap.LeadIn);
        fit.TurnStart.Should().Be(2);
        messages.Skip(fit.TurnStart).Select(m => m.Content).Should().Equal("now", string.Empty, "fresh output");
    }

    [Theory]
    [MemberData(nameof(Windows))]
    public async Task AFailedSummary_IsReported_AndTheRequestIsLeftAsItWas(int window)
    {
        _compactor.CompactAsync(default!, default!, default!, default, default)
            .ReturnsForAnyArgs(Result.Failure<CompactionOutcome>("model down"));
        var messages = new List<LlmMessage> { LlmMessage.System("system"), LlmMessage.User(Share(window, 1.2, 'h')) };
        var turnStart = messages.Count;
        messages.Add(LlmMessage.User("now"));

        var fit = await Create(window).FitAsync(Request(messages, turnStart));

        fit.SummaryFailed.Should().BeTrue();
        fit.Summarized.Should().BeFalse();
        fit.TurnStart.Should().Be(turnStart);
        messages.Should().HaveCount(3);
    }

    [Theory]
    [MemberData(nameof(Windows))]
    public async Task Overflow_ClearsEveryEarlierOutput_AndFoldsTheHistory_WhateverTheEstimate(int window)
    {
        _compactor.CompactAsync(default!, default!, default!, default, default)
            .ReturnsForAnyArgs(Result.Success(CompactionOutcome.Nothing()));
        var messages = new List<LlmMessage> { LlmMessage.System("system"), LlmMessage.User("h") };
        var turnStart = messages.Count;
        messages.Add(LlmMessage.User("now"));
        messages.AddRange(TestTurns.Round("get_status", Share(window, 0.05, 'a'), "call_0"));
        messages.AddRange(TestTurns.Round("get_status", Share(window, 0.05, 'b'), "call_1"));

        var fit = await Create(window).FitAsync(Request(messages, turnStart, overflowed: true));

        fit.ClearedOutputs.Should().Be(1);
        await _compactor.ReceivedWithAnyArgs(1).CompactAsync(default!, default!, default!, default, default);
        Outputs(messages)[0].Should().Match(o => Cleared(o));
        Outputs(messages)[1].Should().Be(Share(window, 0.05, 'b'));
    }

    [Theory]
    [MemberData(nameof(Windows))]
    public async Task Disabled_ChangesNothing(int window)
    {
        _options.Enabled = false;
        var messages = Rounds(("get_status", Share(window, 1.0, 'a')), ("get_status", Share(window, 1.0, 'b')));

        var fit = await Create(window).FitAsync(Request(messages));

        fit.Changed.Should().BeFalse();
        Outputs(messages)[0].Should().Be(Share(window, 1.0, 'a'));
    }

    [Theory]
    [MemberData(nameof(Windows))]
    public async Task TheDuplicatePass_KeepsTheNewestCopy_AndRefersTheOlderOnesToIt(int window)
    {
        var same = Share(window, 0.47, 'd');
        var messages = Rounds(("get_status", same), ("get_status", same), ("get_status", Share(window, 0.1, 'e')));

        await Create(window).FitAsync(Request(messages));

        Outputs(messages).Should().Equal(ContextFitter.DuplicateOutput, same, Share(window, 0.1, 'e'));
    }

    [Theory]
    [MemberData(nameof(Windows))]
    public async Task AClearedResult_IsHermessAccount_WithTheWayBackToIt(int window)
    {
        var messages = new List<LlmMessage> { LlmMessage.System("system"), LlmMessage.User("go") };
        messages.Add(LlmMessage.AssistantToolCalls(
            [new LlmToolCall(new Tool("read_file"), ToolArguments.Of(("server", "valheim"), ("path", "a.log"), ("offset", "3")), "tc_7")]));
        messages.Add(LlmMessage.Tool(new Tool("read_file"), Share(window, 0.7, 'a'), "tc_7"));
        messages.AddRange(TestTurns.Round("get_status", Share(window, 0.7, 'b'), "tc_8"));

        await Create(window).FitAsync(Request(messages));

        var length = Share(window, 0.7, 'a').Length.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);
        Outputs(messages)[0].Should().Be(
            $"[read_file] server=valheim path=a.log ({length} chars result; read it again with read, path \"/conversation/results/tc_7\")");
    }

    [Fact]
    public async Task ASummaryIsPreparedAhead_OnlyWhenATurnLeavesTheConversationNearItsBudget()
    {
        const int window = 10_000;
        var fitter = Create(window);
        _compactor.PrepareAsync(default!, default!, default!, default, default, default).ReturnsForAnyArgs(Result.Success(true));

        await fitter.PrepareAheadAsync(TestTurns.Plugin, Conversation, Family, new LlmUsage(4_000, 100, window));
        await _compactor.DidNotReceiveWithAnyArgs().PrepareAsync(default!, default!, default!, default, default, default);

        // The budget is 8,500 of 10,000 and the lead a fifth of the window: 6,500 tokens in is near enough.
        await fitter.PrepareAheadAsync(TestTurns.Plugin, Conversation, Family, new LlmUsage(6_500, 100, window));
        await _compactor.Received(1).PrepareAsync(TestTurns.Plugin, Conversation, Family, (int)(window * _options.TailFraction), null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task NoSummaryIsPreparedAhead_WhenPreparingAheadIsOff()
    {
        const int window = 10_000;
        _options.PrepareAhead = false;
        var fitter = Create(window);

        await fitter.PrepareAheadAsync(TestTurns.Plugin, Conversation, Family, new LlmUsage(8_000, 100, window));

        await _compactor.DidNotReceiveWithAnyArgs().PrepareAsync(default!, default!, default!, default, default, default);
    }

    // A turn that looks at the screen at every step: a person's picture with the message, then one a tool showed each round.
    private static List<LlmMessage> Looks(int steps)
    {
        var messages = new List<LlmMessage>
        {
            LlmMessage.System("system"), LlmMessage.User("do the thing", [new LlmImage("image/png", [1], "mine.png")]),
        };
        for (var i = 0; i < steps; i++)
        {
            messages.AddRange(TestTurns.Round("look", "Looked.", $"call_{i}"));
            messages.Add(LlmMessage.User("shown", [new LlmImage("image/jpeg", [2], "the picture look returned") { HiddenAs = "[seen]" }]));
        }
        return messages;
    }

    [Fact]
    public async Task ATurnWhoseOwnPicturesNoLongerFit_KeepsTheNewestAndThePersons_AndHidesTheRestAtOnce()
    {
        var messages = Looks(12);

        var fit = await Create(16_384).FitAsync(Request(messages));

        fit.Fits.Should().BeTrue();
        messages.Count(m => m.Images is { Count: > 0 }).Should().Be(2);
        messages[1].Images.Should().ContainSingle("what the person attached stays");
        messages[^1].Images.Should().ContainSingle("the newest is what the model acts on");
        messages.Count(m => m.Content.StartsWith("[seen]", StringComparison.Ordinal)).Should().Be(11);
    }

    [Fact]
    public async Task ATurnWhoseOwnPicturesFit_KeepsEveryOne()
    {
        var messages = Looks(3);

        await Create(16_384).FitAsync(Request(messages));

        messages.Count(m => m.Images is { Count: > 0 }).Should().Be(4);
    }
}
