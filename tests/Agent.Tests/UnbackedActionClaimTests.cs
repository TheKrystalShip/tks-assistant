using TheKrystalShip.Agent.Replies;

namespace TheKrystalShip.Agent.Tests;

/// <summary>
/// The shapes a claim of acting takes, independent of any one assistant's verbs. The verbatim replies
/// each assistant's own vocabulary is judged against live with that assistant; these pin the structure
/// every vocabulary is dropped into.
/// </summary>
public sealed class UnbackedActionClaimTests
{
    private static readonly UnbackedActionClaim Claim = new(new ActionClaimWords
    {
        CompletedVerbs = "staged|paused|stopped|downloaded",
        OfferedVerbs = "stage|pause|stop|download",
        Correction = "\n\nCorrection: nothing was done.",
        RetryNotice = "\n\n(Doing it properly now.)\n\n",
    });

    [Theory]
    [InlineData("I've paused it for you.")]
    [InlineData("I have downloaded Heat.")]
    [InlineData("I just stopped the film.")]
    [InlineData("I successfully paused the room.")]
    // The verb displaced past its object.
    [InlineData("I've got the download staged and ready to go.")]
    // Asserted of the thing rather than the actor.
    [InlineData("The download has been queued. Confirm when you're ready.")]
    // A confirmation prompt that was never posted.
    [InlineData("It is awaiting your confirmation.")]
    [InlineData("Just hit confirm below.")]
    public void A_claim_in_any_of_its_shapes_is_detected(string reply) =>
        Claim.IsPresentIn(reply).Should().BeTrue();

    [Theory]
    // An offer promises nothing and is honest, even naming the same verb.
    [InlineData("I can pause it if you want.")]
    [InlineData("Want me to download it?")]
    [InlineData("Should I stop the film?")]
    // A report of the world is not a report of the assistant's own act.
    [InlineData("Haru paused it a minute ago.")]
    [InlineData("It was downloaded yesterday.")]
    // A verb outside this vocabulary is not a claim in it.
    [InlineData("I've restarted the server.")]
    public void An_honest_reply_is_left_alone(string reply) =>
        Claim.IsPresentIn(reply).Should().BeFalse();

    [Fact]
    public void Empty_replies_are_not_claims()
    {
        Claim.IsPresentIn(null).Should().BeFalse();
        Claim.IsPresentIn("").Should().BeFalse();
        Claim.IsPresentIn("   ").Should().BeFalse();
    }

    [Fact]
    public void An_offer_does_not_launder_a_claim_made_beside_it() =>
        Claim.IsPresentIn("I've paused it. I can also download Heat if you want.").Should().BeTrue();

    [Fact]
    public void Corrected_appends_once_and_only_on_a_turn_that_did_nothing()
    {
        const string claim = "I've paused it.";

        Claim.Corrected(claim, turnActed: false).Should().Be(claim + Claim.Correction);
        Claim.Corrected(claim, turnActed: true).Should().BeSameAs(claim);

        var corrected = claim + Claim.Correction;
        Claim.Corrected(corrected, turnActed: false).Should().BeSameAs(corrected);

        const string honest = "I can pause it.";
        Claim.Corrected(honest, turnActed: false).Should().BeSameAs(honest);
    }

    [Fact]
    public void The_nudge_restates_the_request_and_cuts_a_long_one()
    {
        UnbackedActionClaim.NudgeFor("pause it").Should().Contain("\"pause it\"");
        UnbackedActionClaim.NudgeFor(new string('x', 900)).Should().Contain("…")
            .And.HaveLength(UnbackedActionClaim.NudgeFor(new string('x', 300)).Length + 1);
    }
}
