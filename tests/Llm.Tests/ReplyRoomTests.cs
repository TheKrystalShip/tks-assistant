using FluentAssertions;

using Microsoft.Extensions.Logging.Abstractions;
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
/// A request always leaves the model room to answer. Where everything that may be cleared is spent, the results that are
/// otherwise kept give way, and only as far as they must. The sizes are shares of the window, which is run at three sizes.
/// </summary>
public sealed class ReplyRoomTests
{
    private const string Conversation = "web:abc";
    private const int CharsPerToken = 3;

    private readonly TestConversationStore _store = new();
    private readonly ContextOptions _options = new();
    private readonly IConversationCompactor _compactor = Substitute.For<IConversationCompactor>();

    public ReplyRoomTests() =>
        _compactor.CompactAsync(default!, default!, default!, default, default).ReturnsForAnyArgs(Result.Success(CompactionOutcome.Nothing()));

    public static TheoryData<int> Windows => new() { 8_192, 34_816, 65_536 };

    // Counts a token for every three characters, as a backend with a tokenizer does: exactly.
    private sealed class ExactCounter : ILlmTokenCounter
    {
        public Task<TokenCount?> CountAsync(TokenCountRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult<TokenCount?>(new TokenCount(TokenCalibration.Characters(request.Messages, request.Tools) / CharsPerToken, [], [], []));
    }

    private Task<ContextFit> FitAsync(int window, List<LlmMessage> messages, int turnStart, ILlmTokenCounter? counter = null, bool overflowed = false)
    {
        var options = Options.Create(_options);
        var fitter = new ContextFitter(
            new FixedWindow(window), new FixedImages(new ImageInput(true, 1800)), new TokenCalibration(options),
            counter ?? new ExactCounter(), _store, _compactor, options, NullLogger<ContextFitter>.Instance);
        return fitter.FitAsync(new ContextFitRequest
        {
            Plugin = TestTurns.Plugin,
            ConversationId = Conversation,
            Family = "tests-family",
            Messages = messages,
            TurnStart = turnStart,
            Overflowed = overflowed,
        });
    }

    // Lines of text that take this share of the window.
    private static string Text(int window, double share, char c)
    {
        var line = new string(c, 39) + "\n";
        return string.Concat(Enumerable.Repeat(line, (int)(window * share * CharsPerToken) / line.Length));
    }

    private static bool Account(string output) => output.StartsWith('[') && output.Contains(" chars result", StringComparison.Ordinal);

    private static List<string> Outputs(List<LlmMessage> messages) => [.. messages.Where(m => m.Role == LlmRole.Tool).Select(m => m.Content)];

    // A phone's conversation: the opening takes four fifths of the window, one turn that looked something up came before.
    private static List<LlmMessage> SecondTurn(int window, double before, params double[] now)
    {
        var messages = new List<LlmMessage> { LlmMessage.System(Text(window, 0.8, 's')), LlmMessage.User("When does my insurance end?") };
        messages.AddRange(TestTurns.Round("recall", Text(window, before, 'a'), "call_a"));
        messages.Add(LlmMessage.Assistant("On 13 February."));
        messages.Add(LlmMessage.User("and the phone number?"));
        for (var i = 0; i < now.Length; i++)
            messages.AddRange(TestTurns.Round("recall", Text(window, now[i], (char)('b' + i)), $"call_{(char)('b' + i)}"));
        return messages;
    }

    private const int SecondTurnStart = 5;

    [Theory]
    [MemberData(nameof(Windows))]
    public async Task TheTurnBeforesResult_GivesWay_WhenTheProtectedTailLeavesNoRoomToAnswer(int window)
    {
        var messages = SecondTurn(window, before: 0.1, 0.12);

        var fit = await FitAsync(window, messages, SecondTurnStart);

        fit.EstimatedTokens.Should().BeLessThan((int)(window * 0.95) + 1);
        Outputs(messages)[0].Should().Match(o => Account(o)).And.Contain("call_a");
        Outputs(messages)[1].Should().Be(Text(window, 0.12, 'b'), "the answer is written from it");
        messages[SecondTurnStart].Content.Should().Be("and the phone number?");
    }

    [Theory]
    [MemberData(nameof(Windows))]
    public async Task ARequestThatLeavesRoomToAnswer_KeepsItsProtectedTail_ThoughItIsOverItsBudget(int window)
    {
        var messages = SecondTurn(window, before: 0.06, 0.06);
        var before = messages.ToList();

        var fit = await FitAsync(window, messages, SecondTurnStart);

        fit.Fits.Should().BeFalse();
        fit.ClearedOutputs.Should().Be(0);
        messages.Should().Equal(before);
    }

    [Theory]
    [MemberData(nameof(Windows))]
    public async Task TheTurnsEarlierRounds_GiveWayAfterTheHistory_AndTheNewestStaysWhole(int window)
    {
        var messages = SecondTurn(window, before: 0.05, 0.1, 0.1);

        var fit = await FitAsync(window, messages, SecondTurnStart);

        fit.EstimatedTokens.Should().BeLessThan((int)(window * 0.95) + 1);
        Outputs(messages)[0].Should().Match(o => Account(o));
        Outputs(messages)[1].Should().Match(o => Account(o));
        Outputs(messages)[2].Should().Be(Text(window, 0.1, 'c'));
    }

    [Theory]
    [MemberData(nameof(Windows))]
    public async Task TheNewestResults_AreCutToWhatFits_TheLongestFirst_WithTheWayToTheRest(int window)
    {
        var messages = SecondTurn(window, before: 0.02);
        messages.Add(LlmMessage.AssistantToolCalls(
        [
            new LlmToolCall(new Tool("recall"), ToolArguments.Of(("query", "x")), "call_long"),
            new LlmToolCall(new Tool("recall"), ToolArguments.Of(("query", "y")), "call_short"),
        ]));
        var whole = Text(window, 0.5, 'l');
        messages.Add(LlmMessage.Tool(new Tool("recall"), whole, "call_long"));
        messages.Add(LlmMessage.Tool(new Tool("recall"), "0117 496 0144", "call_short"));

        var fit = await FitAsync(window, messages, SecondTurnStart);

        fit.EstimatedTokens.Should().BeLessThan((int)(window * 0.95) + 1).And.BeGreaterThan((int)(window * 0.88), "no more is cut than has to be");
        var cut = Outputs(messages)[^2];
        cut.Should().StartWith(new string('l', 39)).And.Contain("read on with read").And.Contain("call_long");
        cut.Should().Contain($" of {whole.Count(c => c == '\n')};");
        Outputs(messages)[^1].Should().Be("0117 496 0144");
    }

    // Words, which nothing clears: only a summary makes room, and what stays behind it has to fit beside the opening.
    [Theory]
    [MemberData(nameof(Windows))]
    public async Task AHistoryThatLeavesNoRoom_IsFoldedToATailThatFits_NotToAFifthOfTheWindow(int window)
    {
        var messages = new List<LlmMessage> { LlmMessage.System(Text(window, 0.8, 's')) };
        for (var i = 0; i < 4; i++)
            messages.AddRange([LlmMessage.User(Text(window, 0.03, 'q')), LlmMessage.Assistant(Text(window, 0.02, 'r'))]);
        var turnStart = messages.Count;
        messages.Add(LlmMessage.User(Text(window, 0.03, 'n')));

        await FitAsync(window, messages, turnStart);

        // 95 percent of the window less the opening, the message and a summary.
        await _compactor.Received(1).CompactAsync(
            TestTurns.Plugin, Conversation, "tests-family", Arg.Is<int>(tail => tail > window * 0.05 && tail < window * 0.07), Arg.Any<CancellationToken>());
    }

    [Theory]
    [MemberData(nameof(Windows))]
    public async Task AHistoryThatLeavesRoom_KeepsATailOfAFifth(int window)
    {
        var messages = new List<LlmMessage> { LlmMessage.System(Text(window, 0.8, 's')), LlmMessage.User(Text(window, 0.08, 'q')), LlmMessage.Assistant("r"), LlmMessage.User("n") };

        await FitAsync(window, messages, 3);

        await _compactor.Received(1).CompactAsync(TestTurns.Plugin, Conversation, "tests-family", (int)(window * 0.2), Arg.Any<CancellationToken>());
    }

    [Theory]
    [MemberData(nameof(Windows))]
    public async Task ASizeThatIsOnlyEstimated_TakesNothingFromTheRunningTurn(int window)
    {
        var messages = SecondTurn(window, before: 0.1, 0.1, 0.5);

        await FitAsync(window, messages, SecondTurnStart, new NoTokenCounter());

        Outputs(messages)[0].Should().Match(o => Account(o));
        Outputs(messages)[1].Should().Be(Text(window, 0.1, 'b'));
        Outputs(messages)[2].Should().Be(Text(window, 0.5, 'c'));
    }

    [Theory]
    [MemberData(nameof(Windows))]
    public async Task ARefusedRequest_GivesUpTheProtectedResults_WhateverItsSize(int window)
    {
        var messages = SecondTurn(window, before: 0.02, 0.02, 0.02);

        var fit = await FitAsync(window, messages, SecondTurnStart, overflowed: true);

        fit.Changed.Should().BeTrue();
        Outputs(messages)[..2].Should().OnlyContain(o => Account(o));
        Outputs(messages)[2].Should().Be(Text(window, 0.02, 'c'));
    }

    private static readonly Tool SkillTool = ModelContextProjection.SkillTool;

    private static string SkillBody(int window, string name, double share) => $"<skill_content name=\"{name}\">\n{Text(window, share, name[0])}</skill_content>";

    private static LlmToolCall Load(string name, string id) => new(SkillTool, ToolArguments.Of(("name", name)), id);

    private static IEnumerable<LlmMessage> Loaded(int window, string name, double share, string id) =>
        [LlmMessage.AssistantToolCalls([Load(name, id)]), LlmMessage.Tool(SkillTool, SkillBody(window, name, share), id)];

    private static string Gone(string name) => $"[Skill '{name}' is no longer loaded; if you need its instructions again, load it with skill, name \"{name}\"]";

    [Theory]
    [MemberData(nameof(Windows))]
    public async Task ASkillOfTheHistory_GivesWayWhole_BeforeAnythingOfTheRunningTurn(int window)
    {
        var messages = new List<LlmMessage> { LlmMessage.System(Text(window, 0.75, 's')), LlmMessage.User("Turn on the flashlight") };
        messages.AddRange(Loaded(window, "phone", 0.06, "call_1"));
        messages.AddRange([LlmMessage.AssistantToolCalls([Load("phone", "call_2")]), LlmMessage.Tool(SkillTool, "Skill 'phone' is already loaded above; its instructions are earlier in this conversation.", "call_2")]);
        messages.AddRange([LlmMessage.Assistant("It is on."), LlmMessage.User("What is on this month?")]);
        var turnStart = messages.Count - 1;
        messages.AddRange(TestTurns.Round("recall", Text(window, 0.05, 'r'), "call_3"));
        messages.AddRange(Loaded(window, "calendar", 0.1, "call_4"));

        var fit = await FitAsync(window, messages, turnStart);

        fit.EstimatedTokens.Should().BeLessThan((int)(window * 0.95) + 1);
        fit.Changed.Should().BeTrue();
        Outputs(messages).Should().Equal(Gone("phone"), Gone("phone"), Text(window, 0.05, 'r'), SkillBody(window, "calendar", 0.1));
        messages.Where(m => m.Content == Gone("phone")).Should().OnlyContain(m => m.Cleared, "a backend that holds the conversation opens it again");
    }

    [Theory]
    [MemberData(nameof(Windows))]
    public async Task OfTwoSkillsInOneRound_TheFirstGivesWay_AndTheOneLoadedLastStaysWhole(int window)
    {
        var messages = new List<LlmMessage>
        {
            LlmMessage.System(Text(window, 0.78, 's')), LlmMessage.User("What is on this month?"),
            LlmMessage.AssistantToolCalls([Load("calendar", "call_1"), Load("phone", "call_2")]),
            LlmMessage.Tool(SkillTool, SkillBody(window, "calendar", 0.1), "call_1"), LlmMessage.Tool(SkillTool, SkillBody(window, "phone", 0.1), "call_2"),
        };

        await FitAsync(window, messages, 1);

        Outputs(messages).Should().Equal(Gone("calendar"), SkillBody(window, "phone", 0.1));
    }

    [Theory]
    [MemberData(nameof(Windows))]
    public async Task TheSkillLoadedLast_GivesWayToWhatItWasLoadedFor(int window)
    {
        var messages = new List<LlmMessage> { LlmMessage.System(Text(window, 0.8, 's')), LlmMessage.User("What is on this month?") };
        messages.AddRange(Loaded(window, "calendar", 0.1, "call_1"));
        messages.AddRange(TestTurns.Round("list_month", Text(window, 0.1, 'm'), "call_2"));

        await FitAsync(window, messages, 1);

        Outputs(messages).Should().Equal(Gone("calendar"), Text(window, 0.1, 'm'));
    }

    [Theory]
    [MemberData(nameof(Windows))]
    public async Task ASkillLoadedWithAReading_GivesWayBeforeTheReadingIsCut_AndOneThatAnswersAHeldBackCallStays(int window)
    {
        List<LlmMessage> With(string result, bool failed)
        {
            var skill = new LoadedSkill("calendar", SkillBody(window, "calendar", 0.1));
            return
            [
                LlmMessage.System(Text(window, 0.78, 's')), LlmMessage.User("What is on this month?"),
                LlmMessage.AssistantToolCalls([new LlmToolCall(new Tool("list_month"), ToolArguments.Of(("month", "December")), "call_1")]),
                LlmMessage.Tool(new Tool("list_month"), result + "\n\n" + skill.Text, "call_1").EndingWith(skill, failed),
            ];
        }

        var read = With(Text(window, 0.1, 'm'), failed: false);
        await FitAsync(window, read, 1);
        Outputs(read).Single().Should().Be(Text(window, 0.1, 'm') + "\n\n" + Gone("calendar"));

        var held = With(Text(window, 0.1, 'h'), failed: true);
        var whole = held[^1];
        await FitAsync(window, held, 1);
        held[^1].Should().Be(whole);
    }

    [Theory]
    [MemberData(nameof(Windows))]
    public async Task ASkillLoadedAgain_StandsOnce(int window)
    {
        var messages = new List<LlmMessage> { LlmMessage.System(Text(window, 0.78, 's')), LlmMessage.User("Move the dentist") };
        messages.AddRange(Loaded(window, "calendar", 0.1, "call_1"));
        messages.Add(LlmMessage.Assistant("To when?"));
        messages.Add(LlmMessage.User("Friday"));
        var beside = new LoadedSkill("calendar", SkillBody(window, "calendar", 0.1));
        messages.Add(LlmMessage.AssistantToolCalls([new LlmToolCall(new Tool("move_event"), ToolArguments.Of(("query", "dentist")), "call_2")]));
        messages.Add(LlmMessage.Tool(new Tool("move_event"), "Nothing was done yet.\n\n" + beside.Text, "call_2").EndingWith(beside, failed: true));

        await FitAsync(window, messages, 5);

        Outputs(messages).Should().Equal("[Skill 'calendar' is loaded again below]", "Nothing was done yet.\n\n" + beside.Text);
    }

    [Theory]
    [MemberData(nameof(Windows))]
    public async Task SkillsThatLeaveRoomToAnswer_Stay(int window)
    {
        var messages = new List<LlmMessage> { LlmMessage.System(Text(window, 0.7, 's')), LlmMessage.User("one") };
        messages.AddRange(Loaded(window, "calendar", 0.1, "call_1"));
        messages.AddRange(Loaded(window, "phone", 0.1, "call_2"));
        var before = messages.ToList();

        await FitAsync(window, messages, 1);

        messages.Should().Equal(before);
    }

    // A small model loads a skill again before it calls a tool of it: the answer lists the tools once more, as long as the skill.
    [Theory]
    [MemberData(nameof(Windows))]
    public async Task ASkillAskedForAgain_StaysByItsTools_AndTheyGiveWayToWhatTheCallRead(int window)
    {
        var tools = "\n<skill_tools>\n<tool name=\"list_month\">\n" + Text(window, 0.09, 't') + "</tool>\n</skill_tools>";
        const string Repeat = "Skill 'calendar' is already loaded above; its instructions are earlier in this conversation.";
        var messages = new List<LlmMessage> { LlmMessage.System(Text(window, 0.8, 's')), LlmMessage.User("What is on this month?") };
        messages.AddRange(Loaded(window, "calendar", 0.1, "call_1"));
        messages.AddRange([LlmMessage.AssistantToolCalls([Load("calendar", "call_2")]), LlmMessage.Tool(SkillTool, Repeat + tools, "call_2")]);

        await FitAsync(window, messages, 1);

        Outputs(messages).Should().Equal("[Skill 'calendar' is loaded again below]", "Skill 'calendar' is loaded: act on the request with its tools." + tools);

        messages.AddRange(TestTurns.Round("list_month", Text(window, 0.1, 'm'), "call_3"));
        await FitAsync(window, messages, 1);

        Outputs(messages).Should().Equal("[Skill 'calendar' is loaded again below]", Gone("calendar"), Text(window, 0.1, 'm'));
    }

    [Theory]
    [MemberData(nameof(Windows))]
    public async Task AnAnswerToASecondLoad_ThatTheModelHasGoneOnFrom_KeepsItsFirstLine(int window)
    {
        const string Repeat = "Skill 'calendar' is already loaded above; its instructions are earlier in this conversation.";
        var messages = new List<LlmMessage> { LlmMessage.System(Text(window, 0.72, 's')), LlmMessage.User("What is on this month?") };
        messages.AddRange(Loaded(window, "calendar", 0.1, "call_1"));
        messages.AddRange([LlmMessage.AssistantToolCalls([Load("calendar", "call_2")]),
            LlmMessage.Tool(SkillTool, Repeat + "\n<skill_tools>\n<tool name=\"list_month\">\n" + Text(window, 0.09, 't') + "</tool>\n</skill_tools>", "call_2")]);
        messages.AddRange(TestTurns.Round("list_month", Text(window, 0.1, 'm'), "call_3"));

        await FitAsync(window, messages, 1);

        Outputs(messages).Should().Equal(SkillBody(window, "calendar", 0.1), Repeat, Text(window, 0.1, 'm'));
    }
}
