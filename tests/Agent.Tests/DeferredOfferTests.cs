using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Agent.Profiles;
using TheKrystalShip.Agent.Replies;

namespace TheKrystalShip.Agent.Tests;

/// <summary>
/// What an offer to propose reads like, from replies an assistant ended its turn on, and what a reply
/// that shares its words without offering reads like.
/// </summary>
public sealed class DeferredOfferTests
{
    private static readonly DeferredOffer Offer = DeferredOffer.For("change|update|restart|stop|set");

    [Theory]
    [InlineData("Would you like me to change the level_name to NewWorld?")]
    [InlineData("To fix this, I can set the executable_arguments. Would you like me to propose that change?")]
    [InlineData("If you'd like, I can update the proposal to use one of those.")]
    [InlineData("I can restart it if you want.")]
    [InlineData("Shall I stop the server first?")]
    [InlineData("Do you want me to update the setting?")]
    [InlineData("Would you like me to try restarting it?")]
    [InlineData("Should I start changing the settings?")]
    [InlineData("Do you want me to try stopping it first?")]
    [InlineData("I can change this to a higher value in the configuration; would you like me to do that?")]
    [InlineData("Shall I go ahead?")]
    [InlineData("I propose adding -datapath to the executable_arguments setting. Shall I proceed with this change?")]
    public void An_offer_to_act_is_found(string reply) =>
        Offer.In(reply).Should().NotBeNull();

    [Theory]
    // An offer to look is the other check's.
    [InlineData("Would you like me to check the logs?")]
    // Something the person can do.
    [InlineData("You can change the world name in the panel if you want.")]
    // A limit.
    [InlineData("I can't restart a server on that machine.")]
    // A report.
    [InlineData("I changed nothing; the server restarts at 05:00.")]
    public void A_reply_that_shares_its_words_without_offering_is_left_alone(string reply) =>
        Offer.In(reply).Should().BeNull();

    [Fact]
    public void An_offer_of_the_next_step_after_the_turn_acted_is_left_alone()
    {
        var acted = false;
        var check = ReplyChecks.DeferredOffer(Offer, () => acted);

        check.Inspect("Would you like me to restart it?").Should().NotBeNull();
        acted = true;
        check.Inspect("Would you like me to restart it?").Should().BeNull();
    }

    [Fact]
    public void The_nudge_quotes_the_offer_and_names_both_ways_forward()
    {
        var nudge = DeferredOffer.NudgeFor("Would you like me to restart");

        nudge.Should().Contain("\"Would you like me to restart\"").And.Contain("call the tool now").And.Contain("ask_question");
    }

    [Fact]
    public void Only_an_assistant_with_offered_verbs_and_a_tool_that_acts_is_held_to_acting()
    {
        var guards = new ProfileGuards
        {
            FabricatedFigures = false,
            ActionClaims = new ActionClaimGuard { CompletedVerbs = ["stopped"], OfferedVerbs = ["stop"] },
        };
        var acting = TestProfile.Sample(guards: guards);
        var readOnly = acting with { Tools = [.. acting.Tools.Where(t => t.Class != ToolClasses.Write)] };

        ProfileReplyReview.Checks(acting, "x", () => false).Select(c => c.Name).Should().Contain(ReplyChecks.DeferredOfferName);
        ProfileReplyReview.Checks(readOnly, "x", () => false).Select(c => c.Name).Should().NotContain(ReplyChecks.DeferredOfferName);
    }
}
