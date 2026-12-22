using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Llm.Agent;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// A model that writes nothing after a tool that did what was asked: it is asked again, with its tools and then without,
/// and a turn that changed something and still wrote nothing says the change ran rather than asking to be asked again.
/// </summary>
public class EmptyReplyTests
{
    private static PluginProfile Profile() =>
        Profiles.Kgsm(Profiles.Tool("set_alarm", ToolClasses.Write), Profiles.Tool("get_status"));

    // Answers every tool call the turn makes with the result, and reads the turn to its end.
    private static async Task<List<Frame>> RunAsync(HarnessFixture fx, string hash, string result = "done")
    {
        await using var stream = await fx.OpenTurnAsync(hash, prompt: "remind me to put the bins out at nine");
        var frames = new List<Frame>();
        string? turnId = null;
        while (await stream.NextAsync() is { } frame)
        {
            frames.Add(frame);
            if (frame.Type == "turn.admitted")
                turnId = frame.Str("turnId");
            if (frame.Type == FrameTypes.ToolCalled)
                (await fx.PostResultAsync(turnId!, frame.Str("callId")!, new ToolResultPost { Text = result })).EnsureSuccessStatusCode();
            if (frame.Type is FrameTypes.TurnFinal or "turn.error")
                break;
        }

        return frames;
    }

    [Fact]
    public async Task Nothing_written_after_a_call_made_on_the_first_ask_is_asked_for_again_with_tools_disabled()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile());
        fx.Scheduler.Enqueue(
            Steps.Call(("set_alarm", """{"name":"bins at 21:00"}""")),
            Steps.Say(""),
            Steps.Call(("get_status", """{"name":"alarms"}""")),
            Steps.Say(""),
            Steps.Say("Your alarm for the bins is set for 21:00."));

        var frames = await RunAsync(fx, hash);

        frames.Last().Str("text").Should().Be("Your alarm for the bins is set for 21:00.");
        var requests = fx.Scheduler.Requests.ToArray();
        requests.Should().HaveCount(5);
        requests[^1].Options!.ToolChoice.Should().Be("none", "the second ask ends the turn on an answer, not another call");
        requests[^1].Messages[^1].Content.Should().Be(new LlmAgentOptions().EmptyAfterToolsNote);
        requests[2].Options!.ToolChoice.Should().BeNull("the first ask leaves the tools, for a call still missing");
    }

    [Theory]
    [InlineData("Set an alarm for 21:00. It rings once, today.\nAlarms set before stay on.", "I didn't manage to write my answer, but this was done:\nSet an alarm for 21:00. It rings once, today.")]
    [InlineData("""{"alarm":"21:00"}""", "I didn't manage to write my answer, but the steps shown above ran: check them before asking again.")]
    public async Task A_turn_that_made_a_change_and_never_wrote_says_what_was_done_or_that_it_ran(string result, string told)
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile());
        fx.Scheduler.Enqueue(
            Steps.Call(("set_alarm", """{"name":"bins at 21:00"}""")),
            Steps.Say(""),
            Steps.Say(""),
            Steps.Say(""));

        var frames = await RunAsync(fx, hash, result);

        frames.Last().Str("text").Should().Be(told);
        fx.Scheduler.Requests.Should().HaveCount(4, "the model wrote nothing after its results and was asked twice, no more");
        fx.Scheduler.Requests.Last().Options!.ToolChoice.Should().Be("none");
    }

    [Fact]
    public async Task A_turn_that_only_read_and_never_wrote_asks_to_be_asked_again()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile());
        fx.Scheduler.Enqueue(
            Steps.Call(("get_status", """{"name":"alarms"}""")),
            Steps.Say(""),
            Steps.Say(""),
            Steps.Say(""));

        var frames = await RunAsync(fx, hash);

        frames.Last().Str("text").Should().Be(new LlmAgentOptions().EmptyReplyReply);
    }
}
