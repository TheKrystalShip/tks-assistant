using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Agent.Profiles;
using TheKrystalShip.Agent.Replies;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Agent.Tests;

/// <summary>Claim phrases: an action asserted in any grammatical person, on a turn that staged and ran nothing.</summary>
public sealed class ClaimPhraseTests
{
    private static readonly ActionClaimGuard Guard = new()
    {
        CompletedVerbs = ["staged", "stopped"],
        OfferedVerbs = ["stage", "stop"],
        ClaimPhrases = ["staged and waiting", "waiting for your confirmation", "in the queue"],
    };

    private static ActionClaimWords Words() => new()
    {
        CompletedVerbs = ProfileReplyReview.Alternation(Guard.CompletedVerbs),
        OfferedVerbs = ProfileReplyReview.Alternation(Guard.OfferedVerbs),
        ClaimPhrases = ProfileReplyReview.Alternation(Guard.ClaimPhrases!),
        Correction = "CORRECTION",
        RetryNotice = "RETRY",
    };

    [Theory]
    [InlineData("The installation is staged and waiting.")]
    [InlineData("Installation staged and waiting for you.")]
    [InlineData("Your request is now waiting for your confirmation.")]
    [InlineData("The download sits in the queue behind two others.")]
    [InlineData("Everything went through.\n\nThe restart is In The Queue.")]
    [InlineData("Staged  and-waiting, as asked.")]
    public void APhraseInAnyPersonOrVoice_IsAClaim(string reply)
    {
        new UnbackedActionClaim(Words()).IsPresentIn(reply).Should().BeTrue(reply);
    }

    [Theory]
    [InlineData("I can have it staged and waiting if you like.")]
    [InlineData("Want me to put it in the queue?")]
    [InlineData("Once you confirm, it goes in the queue.")]
    [InlineData("If you say yes it will be staged and waiting.")]
    [InlineData("Should I get it staged and waiting?")]
    [InlineData("Nothing was staged, and nothing is waiting.")]
    [InlineData("There is no queue for that.")]
    public void AnOfferAConditionOrADenial_IsNot(string reply)
    {
        new UnbackedActionClaim(Words()).IsPresentIn(reply).Should().BeFalse(reply);
    }

    [Fact]
    public void ASentenceThatOffers_DoesNotHideAClaimInTheNextOne()
    {
        new UnbackedActionClaim(Words()).IsPresentIn("I can do that. The install is staged and waiting.").Should().BeTrue();
    }

    [Fact]
    public void AGuardWithNoPhrases_BehavesAsBefore()
    {
        var plain = new UnbackedActionClaim(new ActionClaimWords
        {
            CompletedVerbs = ProfileReplyReview.Alternation(["staged"]),
            OfferedVerbs = ProfileReplyReview.Alternation(["stage"]),
            Correction = "c",
            RetryNotice = "r",
        });

        plain.IsPresentIn("The installation is staged and waiting.").Should().BeTrue("the 'is staged' shape already caught this one");
        plain.IsPresentIn("Your request is waiting for your confirmation.").Should().BeFalse();
    }

    // ---- in the review ------------------------------------------------------------------------

    private static Func<string, ReplyReview> Review(Func<bool> acted, ActionClaimGuard? guard = null) =>
        ProfileReplyReview.Create(
            TestProfile.Sample(guards: new ProfileGuards { FabricatedFigures = false, ActionClaims = guard ?? Guard }),
            "install valheim", acted);

    [Fact]
    public void APhraseOnATurnThatStagedNothing_IsSentBackOnce_ThenCorrected()
    {
        var review = Review(() => false, new ActionClaimGuard
        {
            ClaimPhrases = ["staged and waiting"],
            Correction = "CORRECTION",
            RetryNotice = "RETRY",
        });
        const string Reply = "Installation staged and waiting for you.";

        var first = review(Reply);
        first.WantsRetry.Should().BeTrue();
        first.Amendment.Should().Be("RETRY");
        review(Reply).Amendment.Should().Be("CORRECTION");
    }

    [Fact]
    public void APhraseOnATurnThatDidStage_IsLeftAlone()
    {
        Review(() => true)("Installation staged and waiting for you.").Should().Be(ReplyReview.Accept);
    }

    [Fact]
    public void AGuardOfPhrasesAlone_IsAnActiveCheck()
    {
        var profile = TestProfile.Sample(guards: new ProfileGuards
        {
            FabricatedFigures = false,
            ActionClaims = new ActionClaimGuard { ClaimPhrases = ["in the queue"] },
        });

        ProfileReplyReview.Checks(profile, "x", () => false).Select(c => c.Name)
            .Should().Equal(ReplyChecks.UnreadResultsName, ReplyChecks.DeferredLookName, ReplyChecks.UnbackedActionName);
    }

    // ---- registration -------------------------------------------------------------------------

    private static IReadOnlyList<string> Validate(ActionClaimGuard guard) =>
        ProfileValidator.Validate(
            TestProfile.Sample(guards: new ProfileGuards { ActionClaims = guard }),
            new HashSet<string> { "remember", "recall", "forget", "use_skill" });

    [Fact]
    public void PhrasesAlone_AreAGuard_AndPhrasesWithApostrophesAreAccepted()
    {
        Validate(new ActionClaimGuard { ClaimPhrases = ["it's queued", "staged and waiting"] }).Should().BeEmpty();
    }

    [Fact]
    public void AGuardWithNeitherVerbsNorPhrases_IsRefused()
    {
        Validate(new ActionClaimGuard()).Should().ContainSingle().Which.Should().Contain("at least one completed verb or claim phrase");
    }

    [Fact]
    public void ABadPhrase_IsRefused()
    {
        var problems = Validate(new ActionClaimGuard { ClaimPhrases = ["queued", "(a+)+", "", new string('x', 81)] });

        problems.Should().HaveCount(3);
        problems.Should().Contain(p => p.Contains("'(a+)+'"));
    }

    [Fact]
    public void AGuardWithoutPhrases_HashesAsBefore()
    {
        var profile = TestProfile.Sample(guards: new ProfileGuards { ActionClaims = new ActionClaimGuard { CompletedVerbs = ["stopped"] } });

        profile.ToJson().Should().NotContain("claimPhrases");
    }
}
