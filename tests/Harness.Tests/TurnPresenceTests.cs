using System.Net;
using System.Net.Http.Json;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Harness.Tests;

/// <summary>A running turn seen from the person's other surfaces: started and ended events, queued prompts, attaching.</summary>
public class TurnPresenceTests
{
    private const string Una = "user-1";

    private static Task<SseStream> FollowAsync(HarnessFixture fx, string subject = Una) =>
        SseStream.OpenAsync(fx.Client(), new HttpRequestMessage(HttpMethod.Get, HarnessRoutes.PersonEvents(subject)));

    private static async Task<RunningTurns> RunningAsync(HarnessFixture fx, string subject = Una, string? key = HarnessFixture.KgsmKey)
    {
        using var client = fx.Client(key);
        return (await client.GetFromJsonAsync(HarnessRoutes.PersonTurns(subject), AgentContractsJsonContext.Default.RunningTurns))!;
    }

    private static async Task<Frame> NextOfAsync(SseStream events, string type)
    {
        while (await events.NextAsync() is { } frame)
            if (frame.Type == type)
                return frame;
        throw new InvalidOperationException($"No {type} frame arrived.");
    }

    // ---- started and ended --------------------------------------------------------------------

    [Fact]
    public async Task A_turn_is_announced_when_it_starts_and_when_it_ends_to_every_surface_of_the_person()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await using var other = await FollowAsync(fx);
        fx.Scheduler.Enqueue(Steps.Say("Hello."));

        await using (var stream = await fx.OpenTurnAsync(hash, prompt: "status?", conversation: "c7"))
            await stream.ReadToEndAsync();

        var started = await NextOfAsync(other, FrameTypes.TurnStarted);
        started.Str("conversationId").Should().Be("c7");
        started.Str("prompt").Should().Be("status?");
        started.Str("startedBy").Should().Be("Una");
        started.Str("turnId").Should().StartWith("t_");
        started.Data.TryGetProperty("queuedBehind", out _).Should().BeFalse("it ran at once");
        DateTimeOffset.Parse(started.Str("startedAt")!).Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1));
        var ended = await NextOfAsync(other, FrameTypes.TurnEnded);
        ended.Str("turnId").Should().Be(started.Str("turnId"));
        ended.Str("conversationId").Should().Be("c7");
        ended.Str("outcome").Should().Be("ok");
    }

    [Fact]
    public async Task The_started_prompt_is_the_message_as_the_model_reads_it_answers_included()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await using var other = await FollowAsync(fx);
        fx.Scheduler.Enqueue(Steps.Say("Noted."));

        await using (var stream = await fx.OpenTurnAsync(hash, prompt: "", shape: r => r.Answers =
            [new QuestionAnswer { Header = "Genre", Question = "q", Labels = ["Comedy"] }]))
            await stream.ReadToEndAsync();

        (await NextOfAsync(other, FrameTypes.TurnStarted)).Str("prompt").Should().Be("Answers: Genre: Comedy");
    }

    [Fact]
    public async Task Another_persons_turns_are_not_announced()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await using var mine = await FollowAsync(fx);
        fx.Scheduler.Enqueue(Steps.Say("Hi."));

        await using (var stream = await fx.OpenTurnAsync(
            hash, shape: r => r.Person = new TurnPerson { Subject = "user-2", DisplayName = "Bo" }))
            await stream.ReadToEndAsync();

        (await mine.NextAsync(TimeSpan.FromMilliseconds(300)).ContinueWith(t => t.IsCompletedSuccessfully ? t.Result : null)).Should().BeNull();
    }

    // ---- queued -------------------------------------------------------------------------------

    [Fact]
    public async Task A_prompt_on_a_busy_conversation_is_told_it_is_queued_behind_the_running_turn()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await using var other = await FollowAsync(fx);
        fx.Scheduler.Enqueue(Steps.Hang(), Steps.Say("Second answer."));

        await using var first = await fx.OpenTurnAsync(hash, messageId: "m1", prompt: "long one", conversation: "c1");
        var firstId = (await first.NextAsync())!.Str("turnId")!;
        await fx.Scheduler.WaitForRequestsAsync(1);
        await using var second = await fx.OpenTurnAsync(hash, messageId: "m2", prompt: "and another", conversation: "c1");

        var admitted = (await second.NextAsync())!;
        admitted.Type.Should().Be(FrameTypes.TurnAdmitted);
        admitted.Str("queuedBehind").Should().Be(firstId);
        admitted.Data.GetProperty("ahead").GetInt32().Should().Be(1);
        admitted.Str("conversationId").Should().Be("c1");

        var events = new List<Frame>();
        while (events.Count(f => f.Type == FrameTypes.TurnStarted) < 2 && await other.NextAsync() is { } frame)
            events.Add(frame);
        var started = events.Where(f => f.Type == FrameTypes.TurnStarted).ToList();
        started[0].Data.TryGetProperty("queuedBehind", out _).Should().BeFalse();
        started[1].Str("queuedBehind").Should().Be(firstId);
        started[1].Str("prompt").Should().Be("and another");

        var running = await RunningAsync(fx);
        running.Turns.Select(t => (t.TurnId, t.State)).Should().Equal(
            (firstId, TurnStates.Running), (started[1].Str("turnId")!, TurnStates.Queued));
        running.Turns[1].QueuedBehind.Should().Be(firstId);
        running.Turns[1].Prompt.Should().Be("and another");
        fx.Scheduler.Requests.Should().HaveCount(1, "the queued prompt waits for the running turn");

        using var client = fx.Client();
        (await client.DeleteAsync(HarnessRoutes.PersonTurnCancel(Una, firstId))).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await second.ReadToEndAsync()).Last().Str("text").Should().Be("Second answer.");
        var ended = new List<Frame>();
        while (ended.Count < 2)
            ended.Add(await NextOfAsync(other, FrameTypes.TurnEnded));
        ended.Select(f => (f.Str("turnId"), f.Str("outcome"))).Should().Equal(
            (firstId, "cancelled"), (started[1].Str("turnId"), "ok"));
        (await RunningAsync(fx)).Turns.Should().BeEmpty();
    }

    [Fact]
    public async Task A_queued_turn_can_be_cancelled_before_it_ever_runs()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await using var other = await FollowAsync(fx);
        fx.Scheduler.Enqueue(Steps.Hang());

        await using var first = await fx.OpenTurnAsync(hash, messageId: "m1", conversation: "c1");
        var firstId = (await first.NextAsync())!.Str("turnId")!;
        await fx.Scheduler.WaitForRequestsAsync(1);
        await using var second = await fx.OpenTurnAsync(hash, messageId: "m2", conversation: "c1");
        var secondId = (await second.NextAsync())!.Str("turnId")!;

        using var client = fx.Client();
        (await client.DeleteAsync(HarnessRoutes.PersonTurnCancel(Una, secondId))).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await second.ReadToEndAsync()).Last().Str("code").Should().Be("cancelled");
        var ended = await NextOfAsync(other, FrameTypes.TurnEnded);
        (ended.Str("turnId"), ended.Str("outcome")).Should().Be((secondId, "cancelled"));
        fx.Scheduler.Requests.Should().HaveCount(1, "the cancelled turn never reached the model");
        (await RunningAsync(fx)).Turns.Should().ContainSingle().Which.TurnId.Should().Be(firstId);
        await client.DeleteAsync(HarnessRoutes.PersonTurnCancel(Una, firstId));
    }

    [Fact]
    public async Task Turns_of_different_conversations_do_not_queue_behind_each_other()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Hang(), Steps.Say("Elsewhere."));

        await using var first = await fx.OpenTurnAsync(hash, messageId: "m1", conversation: "c1");
        var firstId = (await first.NextAsync())!.Str("turnId")!;
        await fx.Scheduler.WaitForRequestsAsync(1);
        await using var second = await fx.OpenTurnAsync(hash, messageId: "m2", conversation: "c2");

        var admitted = (await second.NextAsync())!;
        admitted.Data.TryGetProperty("queuedBehind", out _).Should().BeFalse();
        admitted.Data.TryGetProperty("ahead", out var ahead).Should().BeTrue();
        ahead.GetInt32().Should().Be(0);
        await second.ReadToEndAsync();
        using var client = fx.Client();
        await client.DeleteAsync(HarnessRoutes.PersonTurnCancel(Una, firstId));
    }

    // ---- attaching ----------------------------------------------------------------------------

    [Fact]
    public async Task Another_surface_follows_a_running_turn_frame_by_frame_from_any_position()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Say("one two three", pieces: 3));

        await using var owner = await fx.OpenTurnAsync(hash, prompt: "count");
        var turnId = (await owner.NextAsync())!.Str("turnId")!;
        await owner.ReadToEndAsync();

        await using var watcher = await SseStream.OpenAsync(
            fx.Client(), new HttpRequestMessage(HttpMethod.Get, HarnessRoutes.PersonTurnEvents(Una, turnId)));
        var frames = await watcher.ReadToEndAsync();
        frames.Select(f => f.Type).Should().ContainInOrder("turn.admitted", "text.delta", "turn.final");
        frames.Last().Str("text").Should().Be("one two three");

        await using var later = await SseStream.OpenAsync(
            fx.Client(), new HttpRequestMessage(HttpMethod.Get, HarnessRoutes.PersonTurnEvents(Una, turnId, after: 2)));
        (await later.ReadToEndAsync()).First().Seq.Should().Be(3);
    }

    [Fact]
    public async Task A_turn_is_followed_listed_and_cancelled_only_through_the_person_who_opened_it()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Hang());
        await using var owner = await fx.OpenTurnAsync(hash);
        var turnId = (await owner.NextAsync())!.Str("turnId")!;
        await fx.Scheduler.WaitForRequestsAsync(1);

        using var client = fx.Client();
        using var otherPlugin = fx.Client(HarnessFixture.MoviesKey);
        (await client.GetAsync(HarnessRoutes.PersonTurnEvents("user-2", turnId))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await otherPlugin.GetAsync(HarnessRoutes.PersonTurnEvents(Una, turnId))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.DeleteAsync(HarnessRoutes.PersonTurnCancel("user-2", turnId))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await RunningAsync(fx, "user-2")).Turns.Should().BeEmpty();
        (await RunningAsync(fx, key: HarnessFixture.MoviesKey)).Turns.Should().BeEmpty();
        (await RunningAsync(fx)).Turns.Should().ContainSingle("the owner still has it, uncancelled");

        await client.DeleteAsync(HarnessRoutes.PersonTurnCancel(Una, turnId));
    }
}
