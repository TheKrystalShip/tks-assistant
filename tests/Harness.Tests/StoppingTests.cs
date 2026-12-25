using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Testing;

namespace TheKrystalShip.Harness.Tests;

/// <summary>What a harness that is told to stop does with the streams it has open.</summary>
public class StoppingTests
{
    private static Task<SseStream> FollowAsync(HarnessFixture fx) =>
        SseStream.OpenAsync(fx.Client(), new HttpRequestMessage(HttpMethod.Get, HarnessRoutes.PersonEvents("user-1")));

    [Fact]
    public async Task A_persons_stream_ends_cleanly_and_the_harness_stops_without_waiting_for_its_reader()
    {
        await using var fx = new HarnessFixture(listening: true);
        await using var person = await FollowAsync(fx);

        var stopped = fx.StopAsync();

        (await person.NextAsync()).Should().BeNull("the stream ends, which a reader tells from one that broke");
        await stopped.WaitAsync(Eventually.Ceiling);
    }

    [Fact]
    public async Task A_running_turn_is_finished_and_its_reader_gets_the_reply_before_the_harness_stops()
    {
        await using var fx = new HarnessFixture(listening: true);
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var written = new TaskCompletionSource();
        fx.Scheduler.Enqueue(Steps.SayAfter(written.Task, "Done in time."));
        await using var turn = await fx.OpenTurnAsync(hash);
        await turn.UntilAsync(FrameTypes.TurnAdmitted);
        await using var person = await FollowAsync(fx);

        var stopped = fx.StopAsync();
        while (await person.NextAsync() is not null)
        {
        }

        stopped.IsCompleted.Should().BeFalse("the turn still runs, and its reader is there");
        written.SetResult();
        (await turn.ReadToEndAsync()).Last().Str("text").Should().Be("Done in time.");
        await stopped.WaitAsync(Eventually.Ceiling);
    }
}
