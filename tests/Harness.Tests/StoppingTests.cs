using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Testing;

namespace TheKrystalShip.Harness.Tests;

/// <summary>What a harness that is told to stop does with the streams it has open.</summary>
public class StoppingTests
{
    private static Task<Page> FollowAsync(HarnessFixture fx) =>
        fx.FollowAsync("user-1");

    [Fact]
    public async Task A_persons_stream_ends_cleanly_and_the_harness_stops_without_waiting_for_its_reader()
    {
        await using var fx = new HarnessFixture(listening: true);
        await using var person = await FollowAsync(fx);

        var stopped = fx.StopAsync();

        await person.Surface.Over.WaitAsync(Eventually.Ceiling);
        await stopped.WaitAsync(Eventually.Ceiling);
    }

    [Fact]
    public async Task A_harness_that_stops_waits_for_no_turn_and_leaves_it_to_be_taken_up_again()
    {
        await using var fx = new HarnessFixture(listening: true);
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Call(("get_status", """{"name":"terraria"}""")));
        await using var turn = await fx.OpenTurnAsync(hash);
        await turn.CalledAsync();

        await fx.StopAsync().WaitAsync(Eventually.Ceiling);

        await turn.Page.Surface.Over.WaitAsync(Eventually.Ceiling);
        turn.Told.StopReason.Should().BeNull("the page is not told that a turn ended which goes on after the restart");
        await using var next = new HarnessFixture(new Dictionary<string, string?>
        {
            ["Conversation:DatabasePath"] = Path.Combine(fx.Root, "state.db"),
        });
        (await next.Core.WorkAsync("kgsm")).Unfinished.Should().ContainSingle();
    }
}
