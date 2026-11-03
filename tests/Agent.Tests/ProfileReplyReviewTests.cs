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
    private static readonly ActionClaimGuard Claims = new()
    {
        CompletedVerbs = ["staged", "stopped", "backed up"],
        OfferedVerbs = ["stage", "stop", "back up"],
    };

    private static PluginProfile Profile(bool figures = true, ActionClaimGuard? claims = null) =>
        TestProfile.Sample(guards: new ProfileGuards { FabricatedFigures = figures, ActionClaims = claims });

    private static Func<string, ReplyReview> Review(
        PluginProfile profile, Func<bool>? acted = null,
        Action<ReplyCheck, ReplyFault, ReplyResolution>? observed = null) =>
        ProfileReplyReview.Create(profile, "stop the server", acted ?? (() => false), observed);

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
    public void AClaimOfActing_OnATurnThatActedOnNothing_IsSentBackThenCorrected()
    {
        var observed = new List<(string Check, ReplyResolution Resolution)>();
        var review = Review(Profile(claims: Claims), observed: (check, _, resolution) => observed.Add((check.Name, resolution)));

        var first = review("I've stopped the server for you.");
        first.WantsRetry.Should().BeTrue();
        first.Nudge.Should().Contain("stop the server");
        first.Amendment.Should().Be(ProfileReplyReview.DefaultRetryNotice);

        var second = review("I've stopped the server for you.");
        second.HasAmendment.Should().BeTrue();
        second.Amendment.Should().Be(ProfileReplyReview.DefaultCorrection);

        observed.Should().Equal(
            (ReplyChecks.UnbackedActionName, ReplyResolution.RePrompted),
            (ReplyChecks.UnbackedActionName, ReplyResolution.Corrected));
    }

    [Fact]
    public void AClaimOfActing_OnATurnThatActed_IsAccepted()
    {
        Review(Profile(claims: Claims), acted: () => true)("I've stopped the server.").Should().Be(ReplyReview.Accept);
    }

    [Fact]
    public void AnOffer_IsNotAClaim_ButIsSentBackToBeProposed()
    {
        var review = Review(Profile(claims: Claims))("I can stop it if you want. Should I stage that?");

        review.WantsRetry.Should().BeTrue();
        review.Nudge.Should().StartWith("Your previous reply offered an action instead of proposing it");
    }

    [Fact]
    public void APhraseVerb_MatchesAcrossSpacesAndHyphens()
    {
        var review = Review(Profile(claims: Claims));

        review("I have backed-up the world.").WantsRetry.Should().BeTrue();
    }

    [Fact]
    public void TheProfilesOwnSentences_AreUsed()
    {
        var claims = Claims with { Correction = " [none]", RetryNotice = " [again]" };
        var review = Review(Profile(claims: claims));

        review("I've staged it.").Amendment.Should().Be(" [again]");
        review("I've staged it.").Amendment.Should().Be(" [none]");
    }

    [Fact]
    public void WithoutClaimWords_NoClaimIsChecked()
    {
        Review(Profile(claims: null))("I've stopped the server.").Should().Be(ReplyReview.Accept);
    }

    [Fact]
    public void APhrasesVerbs_AreMatchedLiterally()
    {
        var claims = new ActionClaimGuard { CompletedVerbs = ["st.p"], OfferedVerbs = [] };
        var review = Review(Profile(claims: claims));

        review("I've stop the server.").Should().Be(ReplyReview.Accept);
        review("I've st.p it.").WantsRetry.Should().BeTrue();
    }

    [Fact]
    public void TheGatesKnowledgeOfActing_BacksTheClaimCheck()
    {
        var profile = Profile(claims: Claims);
        var gate = new ProfileGate(profile);
        var review = ProfileReplyReview.Create(profile, "stop it", gate);

        review("I've stopped it.").WantsRetry.Should().BeTrue();

        gate.Evaluate(LlmToolCall.Create(new Tool("stop_server")));
        gate.Observe("stop_server", isError: true, pending: false);
        ProfileReplyReview.Create(profile, "stop it", gate)("I've stopped it.").WantsRetry.Should().BeTrue("a call that failed backs no claim");

        gate.Observe("stop_server", isError: false, pending: true);
        ProfileReplyReview.Create(profile, "stop it", gate)("I've stopped it.").Should().Be(ReplyReview.Accept);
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

    private static Func<string, ReplyReview> Staging(int staged, bool spoken = false, ActionClaimGuard? claims = null) =>
        ProfileReplyReview.Create(
            Profile(claims: claims ?? Claims), "stop the server", () => true, staged: () => staged, spoken: spoken);

    [Fact]
    public void AReplyThatSaysNothingOfAProposal_IsAmendedWithTheNoteThatItHasNotRun()
    {
        using var turn = ProfileReplyReview.BeginTurn("stop the server");

        var verdict = Staging(1)("Done. I stopped the server.");

        verdict.WantsRetry.Should().BeFalse();
        verdict.Amendment.Should().Be(PendingConfirmationNote.For(1));
    }

    [Fact]
    public void AReplyThatAlreadyAsksForConfirmation_IsLeftAlone()
    {
        using var turn = ProfileReplyReview.BeginTurn("stop the server");

        Staging(2)("I've proposed both; confirm them to go ahead.").Should().Be(ReplyReview.Accept);
    }

    [Fact]
    public void ATurnThatProposedNothing_NeverGetsTheNote()
    {
        using var turn = ProfileReplyReview.BeginTurn("hi");

        Staging(0)("Hello there.").Should().Be(ReplyReview.Accept);
    }

    [Fact]
    public void AVerdictThatSendsTheTurnRoundAgain_IsNotNoted_TheNextReplyIs()
    {
        using var turn = ProfileReplyReview.BeginTurn("p");
        MeasuredValues.Note("Configured port: 27015/udp");
        var review = ProfileReplyReview.Create(Profile(), "p", () => true, staged: () => 1);

        review("It listens on 21075.").WantsRetry.Should().BeTrue();

        var second = review("It listens on 27015.");
        second.Amendment.Should().Contain("has not run yet");
    }

    [Fact]
    public void AnAmendmentTheGuardsMake_AndTheNote_AreBothAppended_WithoutRepeatingEitherOne()
    {
        using var turn = ProfileReplyReview.BeginTurn("how is the port?");
        MeasuredValues.Note("Configured port: 27015/udp");
        var review = ProfileReplyReview.Create(Profile(), "p", () => true, staged: () => 1);

        review("It listens on 21075.");
        var verdict = review("It listens on 21075.");

        verdict.Amendment.Should().StartWith(FabricatedFigureClaim.Correction).And.EndWith(PendingConfirmationNote.For(1));
    }

    [Fact]
    public void TheNoteIsWordedForSpeechWhenTheReplyIsSpoken()
    {
        using var turn = ProfileReplyReview.BeginTurn("stop the server");

        Staging(1, spoken: true)("Done.").Amendment.Should().Be(PendingConfirmationNote.For(1, spoken: true));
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
