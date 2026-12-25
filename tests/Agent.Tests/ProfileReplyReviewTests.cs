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
    public void TheChecksAProfileAsksFor_AreTheHarnessOwn()
    {
        // The sample profile has a tool that makes changes, so whether a change was made is asked first.
        ProfileReplyReview.Checks(Profile()).Select(c => c.Name).Should().Equal(
            ReplyChecks.UnmadeChangeName, ReplyChecks.UnreadResultsName, ReplyChecks.DeferredLookName, ReplyChecks.FabricatedFigureName);
        ProfileReplyReview.Checks(Profile(figures: false)).Select(c => c.Name)
            .Should().Equal(ReplyChecks.UnmadeChangeName, ReplyChecks.UnreadResultsName, ReplyChecks.DeferredLookName);
    }

    [Fact]
    public void AProfileWhoseToolsOnlyRead_IsCheckedForAChangeNotMade_WhileItHasTheMemorysTools()
    {
        var profile = Profile();
        profile.Tools = [.. profile.Tools.Where(t => t.Class is not (ToolClasses.Write or ToolClasses.Reversible))];
        ProfileReplyReview.Checks(profile).Select(c => c.Name).Should().StartWith(ReplyChecks.UnmadeChangeName);

        profile.Memory = false;
        ProfileReplyReview.Checks(profile).Select(c => c.Name).Should().NotContain(ReplyChecks.UnmadeChangeName);
    }

    [Fact]
    public void AProfileWhoseFilesAreWritable_IsCheckedForAChangeNotMade_WhateverItsToolsDo()
    {
        var profile = Profile();
        profile.Tools = [.. profile.Tools.Where(t => t.Class is not (ToolClasses.Write or ToolClasses.Reversible))];
        profile.Memory = false;
        profile.Mount = new AgentMount { Path = "/servers", Writable = true };

        ProfileReplyReview.Checks(profile).Select(c => c.Name).Should().StartWith(ReplyChecks.UnmadeChangeName);
        profile.Mount = new AgentMount { Path = "/servers" };
        ProfileReplyReview.Checks(profile).Select(c => c.Name).Should().NotContain(ReplyChecks.UnmadeChangeName);
    }

    [Fact]
    public void AClaimOfAChange_InATurnWhoseEveryChangeFailed_IsSentBackOnce_ThenCorrected()
    {
        using var turn = MeasuredValues.BeginTurn("stop the server");
        MeasuredValues.NoteChange(made: false);
        var review = ReplyGuard.Review([ReplyChecks.UnmadeChange()]);

        var first = review("I've stopped the server for you.");
        first.WantsRetry.Should().BeTrue();
        first.Nudge.Should().Contain("I've stopped");

        review("The server has been stopped.").Amendment.Should().Be(UnmadeChangeClaim.Correction);
    }

    [Fact]
    public void ATurnThatMadeAChange_OrTriedNone_MayDescribeOne()
    {
        using (MeasuredValues.BeginTurn("stop the server"))
        {
            MeasuredValues.NoteChange(made: false);
            MeasuredValues.NoteChange(made: true);
            ReplyGuard.Review([ReplyChecks.UnmadeChange()])("I've stopped the server.").Should().Be(ReplyReview.Accept);
        }

        using (MeasuredValues.BeginTurn("is it stopped?"))
            ReplyGuard.Review([ReplyChecks.UnmadeChange()])("It has been stopped since noon.").Should().Be(ReplyReview.Accept);
    }

    [Theory]
    [InlineData("I have prepared a draft for the game.", "I have prepared")]
    [InlineData("I've set up the server.", "I've set up")]
    [InlineData("I have configured the port.", "I have configured")]
    [InlineData("I generated the file.", "I generated")]
    [InlineData("The role has been granted.", "has been granted")]
    [InlineData("I have enabled backups.", "I have enabled")]
    [InlineData("I'm preparing a draft.", null)]
    [InlineData("You can set up a server from the blueprint.", null)]
    [InlineData("I've updated ExpRate to 2.", "I've updated")]
    [InlineData("I have submitted the draft.", "I have submitted")]
    [InlineData("I set the difficulty to hard.", "I set")]
    [InlineData("The port has been changed to 8300.", "has been changed")]
    [InlineData("Ketchup is now stopped.", "is now stopped")]
    [InlineData("I haven't changed anything: you declined.", null)]
    [InlineData("I could not stop it: you said no.", null)]
    [InlineData("The setting is `ExpRate` and I've noted it.", null)]
    public void AClaimOfAFinishedChange_IsFoundInWords_AndANonClaimIsNot(string reply, string? claim) =>
        UnmadeChangeClaim.In(reply).Should().Be(claim);

    [Fact]
    public void ATurnWithNoChangeCall_IsHeldOnlyToAClaimOfAChangeMadeNow_AfterAnEarlierChange()
    {
        using var turn = MeasuredValues.BeginTurn("make a draft");
        MeasuredValues.NoteEarlierChange();
        ReplyGuard.Review([ReplyChecks.UnmadeChange()])("I've added the guide to your notes.").Should().Be(ReplyReview.Accept);
        var review = ReplyGuard.Review([ReplyChecks.UnmadeChange()]);

        var first = review("I have now created a valid draft.");
        first.WantsRetry.Should().BeTrue();
        first.Nudge.Should().Contain("called no tool that makes changes");
        review("I've just updated the draft.").Amendment.Should().Be(UnmadeChangeClaim.Correction);
    }

    [Theory]
    [InlineData("I've created the draft earlier; it is called Repo.")]
    [InlineData("The draft has been created already, open it from the drafts list.")]
    [InlineData("I can create a draft if you give me the name.")]
    [InlineData("No, terraria-1 is now stopped.")]
    public void ATurnWithNoChangeCall_MayDescribeAChangeAnEarlierTurnMade(string reply)
    {
        using var turn = MeasuredValues.BeginTurn("what happened to my draft?");

        ReplyGuard.Review([ReplyChecks.UnmadeChange()])(reply).Should().Be(ReplyReview.Accept);
    }

    [Theory]
    [InlineData("I've added the guide to the knowledge base.", "I've added")]
    [InlineData("I have added the guide to my notes.\n\nAnything else?", "I have added")]
    [InlineData("I’ve set up a monitor to let you know as soon as it is ready.", "I’ve set up")]
    [InlineData("I've stopped watching it.", "I've stopped")]
    public void AChangeClaimed_WhereTheConversationHoldsNone_IsAskedFor_ThenCorrected(string reply, string claim)
    {
        using var turn = MeasuredValues.BeginTurn("add this");
        var review = ReplyGuard.Review([ReplyChecks.UnmadeChange()]);

        review(reply).Nudge.Should().Contain(claim.Replace('’', '\'')).And.Contain("Do it now");
        review(reply).Amendment.Should().Be(UnmadeChangeClaim.Correction);
    }

    [Theory]
    [InlineData("I've updated the list:\n- milk\n- eggs")]
    [InlineData("I've added milk.\n\n- milk\n- eggs")]
    [InlineData("I've made it shorter: the server is up.")]
    [InlineData("Once I've added it, a restart applies it.")]
    [InlineData("I've already saved that.")]
    [InlineData("I set reminders and answer questions.")]
    [InlineData("The server has been stopped since noon.")]
    public void AReplyThatCarriesItsWork_OrClaimsNoneOfItsOwn_Stands(string reply)
    {
        using var turn = MeasuredValues.BeginTurn("shorten it");

        ReplyGuard.Review([ReplyChecks.UnmadeChange()])(reply).Should().Be(ReplyReview.Accept);
    }

    [Fact]
    public void AChangeOnlyTurnedAway_IsAskedForAgain_AndAFailedOneIsToldAsNotDone()
    {
        using (MeasuredValues.BeginTurn("wake me at 7"))
        {
            MeasuredValues.NoteChange(made: false, turnedAway: true);
            var review = ReplyGuard.Review([ReplyChecks.UnmadeChange()]);

            review("I have set an alarm for 7:00.").Nudge.Should().Contain("Do it now");
            review("I have set an alarm for 7:00.").Amendment.Should().Be(UnmadeChangeClaim.Correction);
        }

        using (MeasuredValues.BeginTurn("wake me at 7"))
        {
            MeasuredValues.NoteChange(made: false, turnedAway: true);
            MeasuredValues.NoteChange(made: false);

            ReplyGuard.Review([ReplyChecks.UnmadeChange()])("I have set an alarm for 7:00.").Nudge.Should().Contain("say what was not done");
        }
    }

    [Fact]
    public void ATurnThatMadeAChange_MayClaimItNow()
    {
        using var turn = MeasuredValues.BeginTurn("make a draft");
        MeasuredValues.NoteChange(made: true);

        ReplyGuard.Review([ReplyChecks.UnmadeChange()])("I have now created a valid draft.").Should().Be(ReplyReview.Accept);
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
