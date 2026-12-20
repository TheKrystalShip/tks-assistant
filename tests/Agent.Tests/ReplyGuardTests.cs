using TheKrystalShip.Agent.Replies;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Agent.Tests;

/// <summary>
/// How checks become a turn's reply review: one second attempt per check, then a correction, with the
/// first check in order answering.
/// </summary>
public sealed class ReplyGuardTests
{
    private static ReplyCheck Faulty(string name, int attempts = 1) =>
        new(name, reply => reply.Contains("bad", StringComparison.Ordinal)
            ? new ReplyFault($"nudge {name}", $"notice {name}", $"fix {name}")
            : null, attempts);

    [Fact]
    public void A_fault_buys_one_second_attempt_and_then_a_correction()
    {
        var review = ReplyGuard.Review([Faulty("a")]);

        var first = review("bad");
        first.WantsRetry.Should().BeTrue();
        first.Nudge.Should().Be("nudge a");
        first.Amendment.Should().Be("notice a");

        var second = review("bad");
        second.WantsRetry.Should().BeFalse();
        second.Amendment.Should().Be("fix a");
    }

    [Fact]
    public void A_check_may_ask_for_more_attempts_before_the_correction()
    {
        var review = ReplyGuard.Review([Faulty("a", attempts: 2)]);

        review("bad").WantsRetry.Should().BeTrue();
        review("bad").WantsRetry.Should().BeTrue();
        review("bad").WantsRetry.Should().BeFalse();
    }

    [Fact]
    public void A_sound_reply_is_accepted() => ReplyGuard.Review([Faulty("a")])("fine").Should().Be(ReplyReview.Accept);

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

    [Fact]
    public async Task The_figure_check_stays_quiet_on_a_turn_a_tool_showed_a_picture()
    {
        using var turn = MeasuredValues.BeginTurn("what port is in this screenshot?");
        var picture = new LlmImage("image/png", [0x89, 0x50, 0x4E, 0x47]);
        var dispatcher = new MeasuringToolDispatcher(new Answering(new ToolOutput("The picture.", Images: [picture])));

        await dispatcher.ExecuteAsync(LlmToolCall.Create(new Tool("look")));

        ReplyGuard.Review([ReplyChecks.FabricatedFigures()])("It is on 29718.").Should().Be(ReplyReview.Accept);
    }

    private sealed class Answering(ToolOutput output) : IToolDispatcher
    {
        public Task<ToolOutput> ExecuteAsync(LlmToolCall call, CancellationToken cancellationToken = default) => Task.FromResult(output);
    }
}
