using NSubstitute;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Agent.Profiles;
using TheKrystalShip.Agent.Replies;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Agent.Tests;

/// <summary>
/// The reply review a profile drives. The ledger is ambient, so each test opens its own turn and the
/// tests in this class share nothing else.
/// </summary>
public sealed class ProfileReplyReviewTests
{
    private static PluginProfile Profile(bool figures = true) =>
        TestProfile.Sample(guards: new ProfileGuards { FabricatedFigures = figures });

    private static Func<string, ReplyReview> Review(
        PluginProfile profile, Action<ReplyCheck, ReplyFault, ReplyResolution>? observed = null) =>
        ProfileReplyReview.Create(profile, observed);

    [Fact]
    public void AFigureNoToolReported_SendsTheTurnBackOnce_ThenCorrectsIt()
    {
        using var turn = ProfileReplyReview.BeginTurn("how is the port?");
        MeasuredValues.Note("Configured port: 27015/udp");
        var review = Review(Profile());

        var first = review("It listens on 21075.");
        first.WantsRetry.Should().BeTrue();
        first.Nudge.Should().Contain("21075");
        first.Amendment.Should().NotBeNullOrEmpty();

        var second = review("It listens on 21075.");
        second.WantsRetry.Should().BeFalse();
        second.HasAmendment.Should().BeTrue();
    }

    [Fact]
    public void AFigureATool_Reported_IsAccepted()
    {
        using var turn = ProfileReplyReview.BeginTurn("how is the port?");
        MeasuredValues.Note("Configured port: 27015/udp");

        Review(Profile())("It listens on 27015.").Should().Be(ReplyReview.Accept);
    }

    [Fact]
    public void AFigureInThePromptOrContext_CountsAsGiven()
    {
        using var turn = ProfileReplyReview.BeginTurn("is 8211 open?", "Servers: palworld 27015");
        MeasuredValues.Note("open");

        Review(Profile())("Yes, 8211 is open, and the server is on 27015.").Should().Be(ReplyReview.Accept);
    }

    [Fact]
    public void ATurnThatCalledNoTool_IsNotHeldToFigures()
    {
        using var turn = ProfileReplyReview.BeginTurn("what port does minecraft use?");

        Review(Profile())("It defaults to 25565.").Should().Be(ReplyReview.Accept);
    }

    [Fact]
    public void TheFiguresCheck_CanBeTurnedOffByTheProfile()
    {
        using var turn = ProfileReplyReview.BeginTurn("p");
        MeasuredValues.Note("x");

        Review(Profile(figures: false))("It listens on 21075.").Should().Be(ReplyReview.Accept);
    }

    [Fact]
    public void AnAgentsReplyThatPromisesToLookSomethingUp_IsSentBackTwice()
    {
        var review = Review(TestProfile.Sample());

        review("Let me check that for you.").WantsRetry.Should().BeTrue();
        review("Let me check that for you.").WantsRetry.Should().BeTrue();
        review("Let me check that for you.").WantsRetry.Should().BeFalse();
    }

    [Fact]
    public void TheChecksAProfileAsksFor_AreTheHarnessOwn_AndNoneIsAClaimOfActing()
    {
        ProfileReplyReview.Checks(Profile()).Select(c => c.Name)
            .Should().Equal(ReplyChecks.UnreadResultsName, ReplyChecks.DeferredLookName, ReplyChecks.FabricatedFigureName);
        ProfileReplyReview.Checks(Profile(figures: false)).Select(c => c.Name)
            .Should().Equal(ReplyChecks.UnreadResultsName, ReplyChecks.DeferredLookName);
    }

    [Fact]
    public async Task TheMeasuringDispatcher_NotesEveryResult_IntoTheLedger()
    {
        var inner = Substitute.For<IToolDispatcher>();
        inner.ExecuteAsync(Arg.Any<LlmToolCall>(), Arg.Any<CancellationToken>())
            .Returns(new ToolOutput("Configured port: 27015/udp"), ToolOutput.Failure("timed out after 30000 ms"));
        var dispatcher = new MeasuringToolDispatcher(inner);

        using var turn = ProfileReplyReview.BeginTurn("port?");
        MeasuredValues.AnyToolReported.Should().BeFalse();

        var output = await dispatcher.ExecuteAsync(LlmToolCall.Create(new Tool("get_status")));
        await dispatcher.ExecuteAsync(LlmToolCall.Create(new Tool("get_status")));

        output.Summary.Should().Be("Configured port: 27015/udp");
        MeasuredValues.AnyToolReported.Should().BeTrue();
        MeasuredValues.Given.Should().Contain("27015").And.Contain("30000");
        Review(Profile())("It listens on 27015 and timed out after 30000 ms.").Should().Be(ReplyReview.Accept);
    }

    [Fact]
    public async Task TheMeasuringDispatcher_NotesNothing_WhenTheToolThrows()
    {
        var inner = Substitute.For<IToolDispatcher>();
        inner.ExecuteAsync(Arg.Any<LlmToolCall>(), Arg.Any<CancellationToken>())
            .Returns<Task<ToolOutput>>(_ => throw new InvalidOperationException("boom"));

        using var turn = ProfileReplyReview.BeginTurn("p");
        var act = () => new MeasuringToolDispatcher(inner).ExecuteAsync(LlmToolCall.Create(new Tool("t")));

        await act.Should().ThrowAsync<InvalidOperationException>();
        MeasuredValues.AnyToolReported.Should().BeFalse();
    }

    [Fact]
    public async Task ConcurrentCalls_AllReachTheLedger()
    {
        var inner = Substitute.For<IToolDispatcher>();
        inner.ExecuteAsync(Arg.Any<LlmToolCall>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(new ToolOutput($"value {call.Arg<LlmToolCall>().GetString("n")}0000")));
        var dispatcher = new MeasuringToolDispatcher(inner);

        using var turn = ProfileReplyReview.BeginTurn("p");
        await Task.WhenAll(Enumerable.Range(0, 50).Select(n => Task.Run(() =>
            dispatcher.ExecuteAsync(LlmToolCall.Create(
                new Tool("t"), new Dictionary<string, string?> { ["n"] = n.ToString() })))));

        foreach (var n in Enumerable.Range(0, 50))
            MeasuredValues.Given.Should().Contain($"value {n}0000");
    }
}
