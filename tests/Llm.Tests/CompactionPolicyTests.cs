using FluentAssertions;

using NSubstitute;

using TheKrystalShip.Llm.Context;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Tests;

/// <summary>
/// What a checkpoint keeps: a verbatim tail of whole turns within a fifth of the window, a summary that
/// merges into the previous one, the person's messages word for word, and a lead-in on replay.
/// </summary>
public sealed class CompactionPolicyTests
{
    private const string Conversation = "web:abc";
    private const string Family = "tests-family";

    private readonly ILlmClient _llm = Substitute.For<ILlmClient>();
    private readonly TestConversationStore _store = new();
    private readonly List<(IReadOnlyList<LlmMessage> Messages, IReadOnlyList<LlmToolDefinition>? Tools, LlmRequestOptions? Options)> _requests = [];
    private readonly Queue<string> _summaries = new();

    public CompactionPolicyTests() =>
        _llm.ChatAsync(
                Arg.Any<IReadOnlyList<LlmMessage>>(), Arg.Any<IReadOnlyList<LlmToolDefinition>?>(),
                Arg.Any<LlmRequestOptions?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                _requests.Add((call.ArgAt<IReadOnlyList<LlmMessage>>(0).ToList(), call.ArgAt<IReadOnlyList<LlmToolDefinition>?>(1), call.ArgAt<LlmRequestOptions?>(2)));
                var summary = _summaries.Count > 0 ? _summaries.Dequeue() : $"## Objective\nSummary {_requests.Count}.";
                return Result.Success(LlmResponse.Text(summary));
            });

    private ConversationCompactor Compactor(int window = 16_384) =>
        new TestContext(TestScheduler.Over(_llm), _store, window).Compactor;

    private Task Turn(string prompt, string final, params RecordedToolCall[] tools) =>
        TestTurns.AppendAsync(_store, Conversation, prompt, final, tools);

    private async Task<IReadOnlyList<LlmMessage>> ContextAsync() =>
        await _store.GetModelContextAsync(TestTurns.Plugin, Conversation);

    [Fact]
    public async Task TheSummarizer_RunsWithItsOwnPrompt_AndNoTools()
    {
        await Turn("is terraria up?", "Yes.");
        await Turn("how much RAM?", "1.2 GB.");

        var result = await Compactor().CompactAsync(TestTurns.Plugin, Conversation, Family);

        result.Value!.Compacted.Should().BeTrue();
        var request = _requests.Should().ContainSingle().Subject;
        request.Tools.Should().BeNull();
        request.Messages[0].Role.Should().Be(LlmRole.System);
        request.Messages[0].Content.Should().Be(ConversationCompactor.SummarizerPrompt)
            .And.Contain("never answer it, continue it");
        request.Options!.MaxTokens.Should().Be((int)(16_384 * new ContextOptions().SummaryFraction));
    }

    [Fact]
    public async Task ThePersonsMessages_ReachTheSummarizerVerbatim_AndTheSummaryIsTheModelsAlone()
    {
        const string first = "start terraria-1, and never touch Ketchup.\nThat is a standing rule.";
        const string second = "how much RAM is it using?";
        await Turn(first, "Started.");
        await Turn(second, "1.2 GB.");

        var result = await Compactor().CompactAsync(TestTurns.Plugin, Conversation, Family);

        var input = _requests.Single().Messages[1].Content;
        input.Should().Contain(first).And.Contain(second);
        result.Value!.Summary.Should().Be("## Objective\nSummary 1.");
    }

    [Fact]
    public async Task ASecondCheckpoint_UpdatesTheFirst_WithOpenCodesUpdatePrompt()
    {
        await Turn("start terraria-1", "Started.");
        await Turn("never touch Ketchup", "Understood.");
        _summaries.Enqueue("## Objective\nRun terraria-1.\n## Requirements\n- Never touch Ketchup.");
        await Compactor().CompactAsync(TestTurns.Plugin, Conversation, Family);
        await Turn("now stop it", "Stopped.");
        _summaries.Enqueue("## Objective\nRun terraria-1, now stopped.");

        var result = await Compactor().CompactAsync(TestTurns.Plugin, Conversation, Family);

        var input = _requests[1].Messages[1].Content;
        input.Should().Contain("<conversation-checkpoint>").And.Contain("Never touch Ketchup.")
            .And.Contain("now stop it").And.Contain("Update the existing checkpoint in the conversation above")
            .And.Contain("Newer history always takes precedence").And.NotContain("earlier format");
        input.Should().NotContain("never touch Ketchup\nAssistant");
        result.Value!.Summary.Should().Be("## Objective\nRun terraria-1, now stopped.");
    }

    [Fact]
    public async Task TheFirstCheckpoint_GivesTheSummarizerNoPreviousSummary()
    {
        await Turn("a", "b");
        await Turn("c", "d");

        await Compactor().CompactAsync(TestTurns.Plugin, Conversation, Family);

        _requests.Single().Messages[1].Content.Should().NotContain("<conversation-checkpoint>")
            .And.Contain("You MUST summarize the conversation above into a structured summary")
            .And.Contain("## Objective").And.Contain("## Work State").And.Contain("## Relevant Records")
            .And.Contain(ConversationCompactor.Template);
    }

    [Fact]
    public async Task TheSummary_ReplaysBehindALeadIn_ThatSaysItIsBackgroundAndToolsRemain()
    {
        await Turn("start terraria-1", "Started.");
        await Turn("stop it", "Stopped.");

        await Compactor().CompactAsync(TestTurns.Plugin, Conversation, Family);

        var context = await ContextAsync();
        var recap = context.Should().ContainSingle().Subject;
        recap.Role.Should().Be(LlmRole.Assistant);
        recap.Content.Should().StartWith(CheckpointRecap.LeadIn);
        CheckpointRecap.LeadIn.ToLowerInvariant().Should().Contain("reference only")
            .And.Contain("latest user message").And.Contain("tools are still available");
        CheckpointRecap.LeadIn.Length.Should().BeLessThan(60 * 5, "the lead-in is about sixty tokens at most");
    }

    [Theory]
    [InlineData(500)]
    [InlineData(1200)]
    [InlineData(2500)]
    [InlineData(4000)]
    public async Task TheVerbatimTail_FitsTheBudget_AndNeverSplitsACallFromItsResult(int tailTokens)
    {
        for (var i = 0; i < 8; i++)
        {
            await Turn(
                $"question {i} " + new string('q', 600), $"answer {i} " + new string('a', 600),
                TestTurns.Call("get_status", new string('r', 200)), TestTurns.Call("get_logs"));
        }

        var compactor = Compactor();
        var result = await compactor.CompactAsync(TestTurns.Plugin, Conversation, Family, tailTokens);

        result.Value!.Compacted.Should().BeTrue();
        var context = await ContextAsync();
        TestTurns.CallsAreNeverSeparatedFromResults(context).Should().BeTrue();
        context[0].Content.Should().StartWith(CheckpointRecap.LeadIn);
        var tail = context.Skip(1).ToList();
        if (tail.Count > 0)
            tail[0].Role.Should().Be(LlmRole.User, "the tail begins at a turn boundary");
        var tailTokensUsed = new TokenCalibration(Microsoft.Extensions.Options.Options.Create(new ContextOptions()))
            .Estimate(Family, tail, null);
        tailTokensUsed.Should().BeLessThanOrEqualTo(tailTokens);
    }

    [Fact]
    public async Task ATailOfAFifthOfTheWindow_KeepsTheNewestTurns_AndFoldsTheRest()
    {
        for (var i = 0; i < 10; i++)
            await Turn($"question {i} " + new string('q', 300), $"answer {i} " + new string('a', 300));

        // A turn is about 220 tokens, so 450 tokens keep two of them.
        var result = await Compactor().CompactAsync(
            TestTurns.Plugin, Conversation, Family, keepTailTokens: 450);

        result.Value!.Compacted.Should().BeTrue();
        var context = await ContextAsync();
        context.Skip(1).Where(m => m.Role == LlmRole.User).Select(m => m.Content[..10])
            .Should().Equal("question 8", "question 9");
        var folded = _requests.Single().Messages[1].Content;
        folded.Should().Contain("question 0").And.Contain("question 7").And.NotContain("question 8");
    }

    [Fact]
    public async Task ASecondCheckpoint_FoldsTheKeptTailToo_WhenItFallsOutOfTheNewTail()
    {
        for (var i = 0; i < 4; i++)
            await Turn($"question {i} " + new string('q', 300), $"answer {i} " + new string('a', 300));
        var compactor = Compactor();
        await compactor.CompactAsync(TestTurns.Plugin, Conversation, Family, keepTailTokens: 250);
        for (var i = 4; i < 7; i++)
            await Turn($"question {i} " + new string('q', 300), $"answer {i} " + new string('a', 300));

        await compactor.CompactAsync(TestTurns.Plugin, Conversation, Family, keepTailTokens: 250);

        var context = await ContextAsync();
        context.Skip(1).Where(m => m.Role == LlmRole.User).Select(m => m.Content[..10]).Should().Equal("question 6");
        var second = _requests[^1].Messages[1].Content;
        second.Should().Contain("question 4").And.Contain("question 5").And.NotContain("question 6");
    }

    [Fact]
    public async Task WhenTheTailCoversEverything_NothingIsFolded()
    {
        await Turn("a", "b");
        await Turn("c", "d");

        var result = await Compactor().CompactAsync(TestTurns.Plugin, Conversation, Family, keepTailTokens: 8000);

        result.Value!.Compacted.Should().BeFalse();
        _requests.Should().BeEmpty();
        _store.Checkpoints.Should().BeEmpty();
    }

    [Fact]
    public async Task AHugeFront_IsFoldedInSeveralRequests_EachMergingIntoTheRunningSummary()
    {
        for (var i = 0; i < 12; i++)
            await Turn($"question {i} " + new string('q', 400), $"answer {i} " + new string('a', 400));

        var result = await Compactor(window: 1500).CompactAsync(TestTurns.Plugin, Conversation, Family);

        _requests.Count.Should().BeGreaterThan(1);
        _requests[1].Messages[1].Content.Should().Contain("<conversation-checkpoint>").And.Contain("Summary 1.");
        result.Value!.Summary.Should().Be($"## Objective\nSummary {_requests.Count}.");
        foreach (var request in _requests)
        {
            new TokenCalibration(Microsoft.Extensions.Options.Options.Create(new ContextOptions()))
                .Estimate(Family, request.Messages, null).Should().BeLessThan(1500);
        }
    }
    [Fact]
    public async Task ACheckpointInTheEarlierFormat_IsRewrittenToTheTemplate()
    {
        await Turn("a", "b");
        await Turn("c", "d");
        _summaries.Enqueue("## Objective\nOld.\n## Important details\nKept.\n\n## User messages (word for word, oldest first)\n> a");
        await Compactor().CompactAsync(TestTurns.Plugin, Conversation, Family);
        await Turn("e", "f");
        await Turn("g", "h");

        await Compactor().CompactAsync(TestTurns.Plugin, Conversation, Family);

        _requests[^1].Messages[1].Content.Should().Contain(
            "The existing checkpoint was written with an earlier format that recorded far more detail than this one asks for.");
    }

    [Fact]
    public async Task AReplyThatLeavesTheTemplateOut_IsNudgedOnce()
    {
        await Turn("a", "b");
        await Turn("c", "d");
        _summaries.Enqueue("Sure, here is a summary of it all.");
        _summaries.Enqueue("## Objective\nDone properly.");

        var result = await Compactor().CompactAsync(TestTurns.Plugin, Conversation, Family);

        _requests.Should().HaveCount(2);
        _requests[1].Messages[^1].Content.Should().Be(ConversationCompactor.Nudge);
        _requests[1].Messages[^2].Content.Should().Be("Sure, here is a summary of it all.");
        result.Value!.Summary.Should().Be("## Objective\nDone properly.");
    }

    [Fact]
    public async Task APreparedSummary_IsSwappedIn_WithTheTurnsSinceKeptVerbatim_AndNoFurtherRequest()
    {
        for (var i = 0; i < 4; i++)
            await Turn($"question {i}", $"answer {i}");
        var compactor = Compactor();
        _summaries.Enqueue("## Objective\nPrepared.");

        (await compactor.PrepareAsync(TestTurns.Plugin, Conversation, Family, keepTailTokens: 0)).Value.Should().BeTrue();
        await Turn("question 4", "answer 4");
        var result = await compactor.CompactAsync(TestTurns.Plugin, Conversation, Family, keepTailTokens: 0);

        _requests.Should().ContainSingle("the prepared summary is the checkpoint");
        result.Value!.Summary.Should().Be("## Objective\nPrepared.");
        var context = await ContextAsync();
        context[0].Content.Should().Contain("Prepared.");
        context.Skip(1).Where(m => m.Role == LlmRole.User).Select(m => m.Content).Should().Equal("question 4");
    }

    [Fact]
    public async Task APreparedSummary_FromAnEarlierCheckpoint_IsDiscarded_AndTheSummaryWrittenAfresh()
    {
        for (var i = 0; i < 3; i++)
            await Turn($"question {i}", $"answer {i}");
        var compactor = Compactor();
        _summaries.Enqueue("## Objective\nPrepared.");
        await compactor.PrepareAsync(TestTurns.Plugin, Conversation, Family, keepTailTokens: 0);
        await _store.AddCheckpointAsync(TestTurns.Plugin, Conversation, "## Objective\nSomeone compacted meanwhile.");
        await Turn("question 3", "answer 3");
        await Turn("question 4", "answer 4");

        var result = await compactor.CompactAsync(TestTurns.Plugin, Conversation, Family, keepTailTokens: 0);

        _requests.Should().HaveCount(2);
        result.Value!.Summary.Should().NotBe("## Objective\nPrepared.");
    }

    // ---- a summary asked for in the conversation the model server holds

    private async Task<AgentRequestView> HeldAsync() => new(
        [LlmMessage.System("You are the assistant."), .. await ContextAsync()], TestTools.Permissive, 1, null);

    [Fact]
    public async Task ASummaryAskedForInTheConversation_AddsOneMessageToWhatTheServerHolds_AndNamesTheTurnsByTheFirstOneKept()
    {
        for (var i = 0; i < 6; i++)
            await Turn($"question {i} about the server", new string((char)('a' + i), 900));
        var held = await HeldAsync();
        var compactor = Compactor();
        _summaries.Enqueue("## Objective\nThere.");

        (await compactor.PrepareAsync(TestTurns.Plugin, Conversation, Family, keepTailTokens: 700, held)).Value.Should().BeTrue();

        var request = _requests.Should().ContainSingle().Subject;
        request.Messages.Take(held.Messages.Count).Should().Equal(held.Messages);
        request.Messages.Should().HaveCount(held.Messages.Count + 1);
        request.Messages[^1].Role.Should().Be(LlmRole.User);
        request.Messages[^1].Content.Should().Contain("begins \"question 4 about the server\"").And.Contain("call no tool")
            .And.Contain(ConversationCompactor.Template);
        request.Tools.Should().BeSameAs(held.Tools);
        request.Options!.ToolChoice.Should().Be("none");

        await compactor.CompactAsync(TestTurns.Plugin, Conversation, Family, keepTailTokens: 700);
        _requests.Should().ContainSingle();
        var context = await ContextAsync();
        context[0].Content.Should().Contain("There.");
        context.Where(m => m.Role == LlmRole.User).Select(m => m.Content).Should().Equal("question 4 about the server", "question 5 about the server");
    }

    [Fact]
    public async Task WhereAnotherMessageBeginsAsTheFirstKeptOne_TheSummaryIsARequestOfItsOwn()
    {
        for (var i = 0; i < 6; i++)
            await Turn("go on", new string((char)('a' + i), 900));

        await Compactor().PrepareAsync(TestTurns.Plugin, Conversation, Family, keepTailTokens: 700, await HeldAsync());

        _requests.Should().ContainSingle().Which.Messages[0].Content.Should().Be(ConversationCompactor.SummarizerPrompt);
    }

    [Fact]
    public async Task AnAnswerThatGoesOnWithTheConversation_IsNoSummary_AndOneIsWrittenByARequestOfItsOwn()
    {
        for (var i = 0; i < 6; i++)
            await Turn($"question {i}", new string((char)('a' + i), 900));
        var compactor = Compactor();
        _summaries.Enqueue("Of course! The server is running.");
        _summaries.Enqueue("## Objective\nIts own.");

        await compactor.PrepareAsync(TestTurns.Plugin, Conversation, Family, keepTailTokens: 700, await HeldAsync());
        var result = await compactor.CompactAsync(TestTurns.Plugin, Conversation, Family, keepTailTokens: 700);

        _requests.Should().HaveCount(2);
        _requests[1].Messages[0].Content.Should().Be(ConversationCompactor.SummarizerPrompt);
        result.Value!.Summary.Should().Be("## Objective\nIts own.");
    }

    [Fact]
    public async Task ASharedConversationsMessage_IsNamedAsTheModelReadsIt()
    {
        var turn = TestTurns.Turn(Conversation, "stop it now please", "ok") with { UserDisplay = "Ann" };

        ConversationCompactor.Opening([LlmMessage.User("Ann: stop it now please"), LlmMessage.User("Ben: stop it now please")], turn)
            .Should().Be("Ann: stop it now please");
        ConversationCompactor.Opening([LlmMessage.User("something else")], turn).Should().BeNull();
    }
}
