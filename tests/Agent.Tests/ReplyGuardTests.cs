using TheKrystalShip.Agent.Replies;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Agent.Tests;

/// <summary>
/// How checks become a turn's reply review: one second attempt per check, then a correction, with the
/// first check in order answering.
/// </summary>
public sealed class ReplyGuardTests
{
    private static readonly UnbackedActionClaim Claim = new(new ActionClaimWords
    {
        CompletedVerbs = "paused",
        OfferedVerbs = "pause",
        Correction = "\n\nCorrection: nothing was paused.",
        RetryNotice = "\n\n(Pausing it properly now.)\n\n",
    });

    [Fact]
    public void A_fault_buys_one_second_attempt_and_then_a_correction()
    {
        var review = ReplyGuard.Review([ReplyChecks.UnbackedAction(Claim, "pause it", () => false)]);

        var first = review("I've paused it.");
        first.WantsRetry.Should().BeTrue();
        first.Nudge.Should().Contain("\"pause it\"");
        first.Amendment.Should().Be(Claim.RetryNotice);

        var second = review("I've paused it.");
        second.WantsRetry.Should().BeFalse();
        second.Amendment.Should().Be(Claim.Correction);
    }

    [Fact]
    public void A_claim_on_a_turn_whose_call_was_refused_is_sent_back_to_say_so_and_not_to_call_again()
    {
        var review = ReplyGuard.Review([ReplyChecks.UnbackedAction(Claim, "pause it", () => false, () => true)]);

        var first = review("I've paused it.");

        first.WantsRetry.Should().BeTrue();
        first.Nudge.Should().Be(UnbackedActionClaim.RefusedNudge);
        first.Nudge.Should().Contain("Do not call it again");
        first.Nudge.Should().NotContain("reply with the tool call");
    }

    [Fact]
    public void A_sound_reply_is_accepted() =>
        ReplyGuard.Review([ReplyChecks.UnbackedAction(Claim, "pause it", () => false)])("I can pause it.")
            .Should().Be(ReplyReview.Accept);

    [Fact]
    public void The_action_check_never_speaks_once_the_turn_has_acted()
    {
        var acted = false;
        var review = ReplyGuard.Review([ReplyChecks.UnbackedAction(Claim, "pause it", () => acted)]);

        acted = true;

        review("I've paused it.").Should().Be(ReplyReview.Accept);
    }

    [Fact]
    public void Each_check_has_its_own_second_attempt_and_the_first_in_order_answers()
    {
        var seen = new List<(string, ReplyResolution)>();
        ReplyCheck Always(string name) => new(name, _ => new ReplyFault($"nudge {name}", "notice", $"fix {name}"));

        var review = ReplyGuard.Review([Always("a"), Always("b")], (check, _, how) => seen.Add((check.Name, how)));

        review("x").Nudge.Should().Be("nudge a");
        review("x").Amendment.Should().Be("fix a");

        seen.Should().Equal(("a", ReplyResolution.RePrompted), ("a", ReplyResolution.Corrected));
    }

    [Fact]
    public void The_figure_check_reads_what_the_turn_was_given_and_names_the_figures()
    {
        using var turn = MeasuredValues.BeginTurn("what port is it on?");
        MeasuredValues.Note("Configured ports: 8211/udp, 27015/udp");

        ReplyFault? caught = null;
        var review = ReplyGuard.Review([ReplyChecks.FabricatedFigures()], (_, fault, _) => caught = fault);

        review("It is on 21075.").WantsRetry.Should().BeTrue();
        caught!.Detail.Should().Be("21075");
        review("It is on 27015.").Should().Be(ReplyReview.Accept);
    }

    [Fact]
    public void The_figure_check_stays_quiet_on_a_turn_no_tool_reported_on()
    {
        using var turn = MeasuredValues.BeginTurn("what port does minecraft use?");

        ReplyGuard.Review([ReplyChecks.FabricatedFigures()])("Minecraft defaults to 25565.")
            .Should().Be(ReplyReview.Accept);
    }
}
