using System.Net;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Harness.Tests;

public class StreamTests
{
    private static async Task<string> TurnIdOfAsync(SseStream stream) => (await stream.NextAsync())!.Str("turnId")!;

    [Fact]
    public async Task A_reattach_replays_the_frames_after_a_position()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Say("one two three four", pieces: 4));

        await using var live = await fx.OpenTurnAsync(hash);
        var all = await live.ReadToEndAsync();
        var turnId = all.First().Str("turnId")!;

        await using var everything = await fx.ReattachAsync(turnId, after: 0);
        (await everything.ReadToEndAsync()).Select(f => f.Seq).Should().Equal(all.Select(f => f.Seq));

        await using var tail = await fx.ReattachAsync(turnId, after: 3);
        var replayed = await tail.ReadToEndAsync();
        replayed.Select(f => f.Seq).Should().Equal(all.Where(f => f.Seq > 3).Select(f => f.Seq));
        replayed.Last().Type.Should().Be("turn.final");
    }

    [Fact]
    public async Task A_reattach_can_name_its_position_as_last_event_id()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await using var live = await fx.OpenTurnAsync(hash);
        var all = await live.ReadToEndAsync();

        using var client = fx.Client();
        var request = new HttpRequestMessage(HttpMethod.Get, $"/turns/{all.First().Str("turnId")}/events");
        request.Headers.Add("Last-Event-ID", "1");
        await using var tail = await SseStream.OpenAsync(client, request);

        (await tail.ReadToEndAsync()).First().Seq.Should().Be(2);
    }

    [Fact]
    public async Task The_log_is_bounded_and_a_reattach_past_it_is_told_where_it_resumes()
    {
        await using var fx = new HarnessFixture(new Dictionary<string, string?> { ["Harness:MaxLogFrames"] = "5" });
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Say(new string('x', 40), pieces: 20));

        await using var live = await fx.OpenTurnAsync(hash);
        var turnId = await TurnIdOfAsync(live);
        await live.ReadToEndAsync();

        await using var replay = await fx.ReattachAsync(turnId, after: 0);
        var frames = await replay.ReadToEndAsync();

        // admitted, 20 deltas, the step's end and final: 23 frames, of which the last 5 are held.
        frames.Select(f => f.Type).Should().Equal(
            "log.gap", "text.delta", "text.delta", "text.delta", "step.ended", "turn.final");
        frames[0].Long("firstSeq").Should().Be(19);
        frames[0].Seq.Should().Be(18);
        frames.Skip(1).Select(f => f.Seq).Should().Equal(19, 20, 21, 22, 23);
    }

    [Fact]
    public async Task A_finished_turns_log_and_message_id_are_dropped_after_the_retention()
    {
        await using var fx = new HarnessFixture(new Dictionary<string, string?> { ["Harness:LogRetention"] = "00:00:00.3" });
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await using var live = await fx.OpenTurnAsync(hash, messageId: "once");
        var turnId = await TurnIdOfAsync(live);
        await live.ReadToEndAsync();

        await using (var kept = await fx.ReattachAsync(turnId))
            kept.Status.Should().Be(HttpStatusCode.OK);
        await Task.Delay(700);

        await using var gone = await fx.ReattachAsync(turnId);
        gone.Status.Should().Be(HttpStatusCode.NotFound);
        await using var again = await fx.OpenTurnAsync(hash, messageId: "once");
        (await again.NextAsync())!.Str("turnId").Should().NotBe(turnId);
    }

    [Fact]
    public async Task A_turn_belongs_to_the_plugin_that_opened_it()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await fx.RegisterAsync(Profiles.Kgsm() with { Id = "movies" }, HarnessFixture.MoviesKey);
        fx.Scheduler.Enqueue(Steps.Hang());
        await using var live = await fx.OpenTurnAsync(hash);
        var turnId = await TurnIdOfAsync(live);

        await using var events = await fx.ReattachAsync(turnId, key: HarnessFixture.MoviesKey);
        events.Status.Should().Be(HttpStatusCode.NotFound);
        using var other = fx.Client(HarnessFixture.MoviesKey);
        (await other.DeleteAsync(HarnessRoutes.Turn(turnId))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await other.GetAsync(HarnessRoutes.Pending(turnId))).StatusCode.Should().Be(HttpStatusCode.NotFound);

        using var owner = fx.Client();
        (await owner.DeleteAsync(HarnessRoutes.Turn(turnId))).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Delete_cancels_a_running_turn()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fx.Scheduler.Enqueue(Steps.Hang(cancelled));
        await using var live = await fx.OpenTurnAsync(hash);
        var turnId = await TurnIdOfAsync(live);
        await fx.Scheduler.WaitForRequestsAsync(1);

        using var client = fx.Client();
        (await client.DeleteAsync(HarnessRoutes.Turn(turnId))).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var rest = await live.ReadToEndAsync();
        rest.Should().ContainSingle().Which.Type.Should().Be("turn.error");
        rest[0].Str("code").Should().Be("cancelled");
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));

        (await client.DeleteAsync(HarnessRoutes.Turn("t_unknown"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Cancelling_a_turn_abandons_the_calls_it_waits_on()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Call(("get_status", """{"name":"x"}""")));
        await using var live = await fx.OpenTurnAsync(hash);
        var (called, before) = await live.UntilAsync(FrameTypes.ToolCalled);
        var turnId = before.First().Str("turnId")!;

        using var client = fx.Client();
        await client.DeleteAsync(HarnessRoutes.Turn(turnId));
        var rest = await live.ReadToEndAsync();

        rest.Last().Type.Should().Be("turn.error");
        (await fx.PostResultAsync(turnId, called.Str("callId")!, new ToolResultPost { Text = "late" })).StatusCode
            .Should().Be(HttpStatusCode.Conflict);
        (await fx.PendingAsync(turnId)).Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_turn_without_a_listener_is_cancelled_after_the_grace_unless_one_reattaches()
    {
        await using var fx = new HarnessFixture(new Dictionary<string, string?> { ["Harness:DisconnectGrace"] = "00:00:00.8" });
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fx.Scheduler.Enqueue(Steps.Hang(cancelled));

        var live = await fx.OpenTurnAsync(hash);
        var turnId = await TurnIdOfAsync(live);
        await fx.Scheduler.WaitForRequestsAsync(1);
        await live.DisposeAsync();

        // Back within the grace: the turn is kept, and stays kept for as long as the reader stays.
        await Task.Delay(300);
        await using (var again = await fx.ReattachAsync(turnId, after: 1))
        {
            again.Status.Should().Be(HttpStatusCode.OK);
            await Task.Delay(1400);
            cancelled.Task.IsCompleted.Should().BeFalse("a listener is attached");
        }

        // Gone for longer than the grace: the turn is cancelled.
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await using var after = await fx.ReattachAsync(turnId, after: 0);
        var frames = await after.ReadToEndAsync();
        frames.Select(f => f.Type).Should().Equal("turn.admitted", "turn.error");
        frames.Last().Str("code").Should().Be("cancelled");
    }

    [Fact]
    public async Task A_quiet_stream_carries_heartbeats_that_are_not_in_the_log()
    {
        await using var fx = new HarnessFixture(new Dictionary<string, string?> { ["Harness:Heartbeat"] = "00:00:00.2" });
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Hang());
        await using var live = await fx.OpenTurnAsync(hash);
        var turnId = await TurnIdOfAsync(live);

        var beat = await live.NextAsync();

        beat!.Type.Should().Be("heartbeat");
        beat.Id.Should().BeNull();
        beat.Seq.Should().Be(1);

        using var client = fx.Client();
        await client.DeleteAsync(HarnessRoutes.Turn(turnId));
        var rest = await live.ReadToEndAsync();
        rest.Last().Type.Should().Be("turn.error");
        rest.Where(f => f.Type != "heartbeat").Select(f => f.Seq).Should().Equal(2);
    }
}
