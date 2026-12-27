using System.Net;
using System.Net.Http.Json;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Harness.Tests;

/// <summary>A running turn seen from the person's other surfaces: started and ended events, attaching.</summary>
public class TurnPresenceTests
{
    private const string Una = "user-1";

    private static Task<Page> FollowAsync(HarnessFixture fx, string subject = Una) =>
        fx.FollowAsync(subject);

    private static RunningTurns Running(HarnessFixture fx, string subject = Una, string agent = "kgsm") =>
        fx.Core.RunningTurnsOf(agent, subject);

    // ---- started and ended --------------------------------------------------------------------

    [Fact]
    public async Task A_turn_is_announced_when_it_starts_and_when_it_ends_to_every_surface_of_the_person()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await using var other = await FollowAsync(fx);
        fx.Scheduler.Enqueue(Steps.Say("Hello."));

        await using (var stream = await fx.OpenTurnAsync(hash, prompt: "status?", conversation: "c7"))
            await stream.EndedAsync();

        var started = await other.HappenedAsync<TurnStartedEvent>();
        started.ConversationId.Should().Be("c7");
        started.Prompt.Should().Be("status?");
        started.StartedBy.Should().Be("Una");
        started.TurnId.Should().StartWith("t_");
        started.StartedAt.Should().Be(fx.Clock.GetUtcNow(), "the turn is stamped by the harness's clock");
        var ended = await other.HappenedAsync<TurnEndedEvent>();
        ended.TurnId.Should().Be(started.TurnId);
        ended.ConversationId.Should().Be("c7");
        ended.Outcome.Should().Be("ok");
    }

    [Fact]
    public async Task The_started_prompt_is_the_message_as_the_model_reads_it_answers_included()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await using var other = await FollowAsync(fx);
        fx.Scheduler.Enqueue(Steps.Say("Noted."));

        await using (var stream = await fx.OpenTurnAsync(hash, prompt: "", terms: new AcpTerms
                     { Answers = [new QuestionAnswer { Header = "Genre", Question = "q", Labels = ["Comedy"] }] }))
            await stream.EndedAsync();

        (await other.HappenedAsync<TurnStartedEvent>()).Prompt.Should().Be("Answers: Genre: Comedy");
    }

    [Fact]
    public async Task Another_persons_turns_are_not_announced()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await using var mine = await FollowAsync(fx);
        fx.Scheduler.Enqueue(Steps.Say("Hi."));

        await using (var stream = await fx.OpenTurnAsync(
            hash, subject: "user-2"))
            await stream.EndedAsync();

        // The person's own turn is told after the other's would have been.
        await using (var own = await fx.OpenTurnAsync(hash, messageId: "own", conversation: "own"))
            await own.EndedAsync();
        (await mine.HappenedAsync<TurnStartedEvent>()).ConversationId.Should().Be("own");
    }

    // ---- queued -------------------------------------------------------------------------------

    [Fact]
    public async Task Turns_of_different_conversations_do_not_queue_behind_each_other()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Hang(), Steps.Say("Elsewhere."));

        await using var first = await fx.OpenTurnAsync(hash, messageId: "m1", conversation: "c1");
        var firstId = first.Id;
        await fx.Scheduler.WaitForRequestsAsync(1);
        await using var second = await fx.OpenTurnAsync(hash, messageId: "m2", conversation: "c2");

        second.Held.Should().BeFalse();
        await second.EndedAsync();
        fx.Core.FindOf("kgsm", Una, firstId)!.Cancel();
    }

    // ---- attaching ----------------------------------------------------------------------------

    [Fact]
    public async Task Another_surface_follows_a_running_turn_frame_by_frame_from_any_position()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Say("one two three", pieces: 3));

        await using var owner = await fx.OpenTurnAsync(hash, prompt: "count");
        var turnId = owner.Id;
        await owner.EndedAsync();

        await using var elsewhere = await fx.PageAsync(Una);
        var frames = await (await elsewhere.ShowAsync(turnId)).EndedAsync();
        frames.StopReason.Should().Be("end_turn");
        frames.Reply.Should().Be("one two three");
    }

    [Fact]
    public async Task A_turn_is_followed_listed_and_cancelled_only_through_the_person_who_opened_it()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Hang());
        await using var owner = await fx.OpenTurnAsync(hash);
        var turnId = owner.Id;
        await fx.Scheduler.WaitForRequestsAsync(1);

        await using var stranger = await fx.PageAsync("user-2");
        await using var otherAgent = await fx.PageAsync(Una, "movies");
        await (await stranger.ShowAsync(turnId)).IsNotShownAsync();
        await (await otherAgent.ShowAsync(turnId)).IsNotShownAsync();
        fx.Core.FindOf("kgsm", "user-2", turnId).Should().BeNull();
        (Running(fx, "user-2")).Turns.Should().BeEmpty();
        (Running(fx, agent: "movies")).Turns.Should().BeEmpty();
        (Running(fx)).Turns.Should().ContainSingle("the owner still has it, uncancelled");

        fx.Core.FindOf("kgsm", Una, turnId)!.Cancel();
    }
}
