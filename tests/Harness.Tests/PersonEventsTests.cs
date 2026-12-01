using System.Net;
using System.Net.Http.Json;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Conversations;

namespace TheKrystalShip.Harness.Tests;

public class PersonEventsTests
{
    private static Task<SseStream> FollowAsync(HarnessFixture fx, string subject = "user-1", long after = 0, string? key = HarnessFixture.KgsmKey) =>
        SseStream.OpenAsync(fx.Client(key), new HttpRequestMessage(HttpMethod.Get, HarnessRoutes.PersonEvents(subject, after)));

    private static async Task StartConversationAsync(HarnessFixture fx, string id, string subject = "user-1")
    {
        using var client = fx.Client();
        var response = await client.PostAsync(
            HarnessRoutes.Conversations(subject),
            JsonContent.Create(new StartConversationRequest { ConversationId = id }, AgentContractsJsonContext.Default.StartConversationRequest));
        response.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task A_reader_that_only_watches_does_not_make_the_person_followed_and_a_surface_does()
    {
        await using var fx = new HarnessFixture();
        var events = fx.Services.GetRequiredService<PersonEvents>();

        await using (var watching = await SseStream.OpenAsync(
            fx.Client(), new HttpRequestMessage(HttpMethod.Get, HarnessRoutes.PersonEvents("user-1", watch: true))))
        {
            events.Followed("kgsm", "user-1").Should().BeFalse("the front's permanent reader is no person following");

            await using var surface = await FollowAsync(fx);
            events.Followed("kgsm", "user-1").Should().BeTrue();
        }
    }

    [Fact]
    public async Task A_conversation_started_is_news_to_every_surface_following_the_person()
    {
        await using var fx = new HarnessFixture();
        await using var first = await FollowAsync(fx);
        await using var second = await FollowAsync(fx);

        await StartConversationAsync(fx, "c1");

        foreach (var surface in new[] { first, second })
        {
            var started = (await surface.UntilAsync(FrameTypes.ConversationStarted)).Found;
            started.Str("conversationId").Should().Be("c1");
            started.Seq.Should().Be(1);
            started.Id.Should().Be(1);
        }
    }

    [Fact]
    public async Task Another_persons_events_and_another_plugins_stay_out_of_the_stream()
    {
        await using var fx = new HarnessFixture();
        await using var mine = await FollowAsync(fx);

        await StartConversationAsync(fx, "someone-elses", subject: "user-2");
        await StartConversationAsync(fx, "mine");

        (await mine.NextAsync())!.Str("conversationId").Should().Be("mine");

        await using var other = await FollowAsync(fx, key: HarnessFixture.MoviesKey);
        await StartConversationAsync(fx, "again");
        (await mine.NextAsync())!.Str("conversationId").Should().Be("again");
        (await other.NextAsync(TimeSpan.FromMilliseconds(300)).ContinueWith(t => t.IsCanceled || t.IsFaulted ? null : t.Result))
            .Should().BeNull("the other plugin follows its own people");
    }

    [Fact]
    public async Task A_reader_that_comes_back_is_replayed_what_it_missed()
    {
        await using var fx = new HarnessFixture();
        await StartConversationAsync(fx, "a");
        await StartConversationAsync(fx, "b");
        await StartConversationAsync(fx, "c");

        await using var late = await FollowAsync(fx, after: 1);

        (await late.NextAsync())!.Str("conversationId").Should().Be("b");
        (await late.NextAsync())!.Str("conversationId").Should().Be("c");
    }

    [Fact]
    public async Task A_position_from_a_log_that_no_longer_exists_is_told_so_and_replayed_from_the_start()
    {
        await using var fx = new HarnessFixture();
        await StartConversationAsync(fx, "a");

        await using var stale = await FollowAsync(fx, after: 40);

        var first = (await stale.NextAsync())!;
        first.Type.Should().Be(FrameTypes.LogGap);
        first.Long("firstSeq").Should().Be(1);
        (await stale.NextAsync())!.Str("conversationId").Should().Be("a");
    }

    [Fact]
    public async Task A_log_that_outgrows_its_bound_drops_the_oldest_and_says_so()
    {
        await using var fx = new HarnessFixture(new Dictionary<string, string?> { ["Harness:MaxPersonEvents"] = "2" });
        foreach (var id in new[] { "a", "b", "c", "d" })
            await StartConversationAsync(fx, id);

        await using var stream = await FollowAsync(fx);

        (await stream.NextAsync())!.Long("firstSeq").Should().Be(3);
        (await stream.NextAsync())!.Str("conversationId").Should().Be("c");
        (await stream.NextAsync())!.Str("conversationId").Should().Be("d");
    }

    [Fact]
    public async Task A_turn_recorded_a_switch_flipped_and_a_conversation_hidden_are_each_an_event()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await using var follower = await FollowAsync(fx);
        fx.Scheduler.Enqueue(Steps.Say("Hello."));

        await using (var turn = await fx.OpenTurnAsync(hash))
            await turn.ReadToEndAsync();
        var updated = (await follower.UntilAsync(FrameTypes.ConversationUpdated)).Found;
        updated.Str("conversationId").Should().Be("c1");
        updated.Str("change").Should().Be(ConversationChanges.Turn);

        using var client = fx.Client();
        await client.PostAsync(
            HarnessRoutes.Command("think"),
            JsonContent.Create(
                new CommandRequest { Subject = "user-1", ConversationId = "c1", Argument = "on" },
                AgentContractsJsonContext.Default.CommandRequest));
        var switches = (await follower.UntilAsync(FrameTypes.ConversationSwitches)).Found;
        switches.Str("conversationId").Should().Be("c1");
        switches.Data.GetProperty("think").GetBoolean().Should().BeTrue();

        (await client.DeleteAsync(HarnessRoutes.Conversation("user-1", "c1"))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await follower.UntilAsync(FrameTypes.ConversationDeleted)).Found.Str("conversationId").Should().Be("c1");
    }

    [Fact]
    public async Task A_change_made_and_then_undone_reaches_a_surface_that_is_not_on_the_turn()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm(Profiles.Tool("start_server", ToolClasses.Reversible)));
        await using var follower = await FollowAsync(fx);
        fx.Scheduler.Enqueue(Steps.Call(("start_server", """{"name":"x"}""")), Steps.Say("Started it."));

        await using var turn = await fx.OpenTurnAsync(hash);
        var (called, before) = await turn.UntilAsync(FrameTypes.ToolCalled);
        await fx.PostResultAsync(before.First().Str("turnId")!, called.Str("callId")!, new ToolResultPost
        {
            Text = "Started.",
            Pending = new PendingConfirmation { Handle = "h1", Kind = ConfirmationKinds.Change, Verb = "start", Subject = "Ketchup", Target = "Ketchup", Summary = "Started it." },
        });

        var pending = (await follower.UntilAsync(FrameTypes.ConfirmationPending)).Found;
        pending.Data.GetProperty("confirmation").GetProperty("handle").GetString().Should().Be("h1");
        pending.Str("conversationId").Should().Be("c1");

        using var client = fx.Client();
        await client.PostAsync(
            HarnessRoutes.Confirmation("user-1", "c1", "h1"),
            JsonContent.Create(
                new ConfirmationOutcomePost { Status = ConfirmationStatuses.Undone, Result = "Stopped." },
                AgentContractsJsonContext.Default.ConfirmationOutcomePost));
        var resolved = (await follower.UntilAsync(FrameTypes.ConfirmationResolved)).Found;
        resolved.Str("handle").Should().Be("h1");
        resolved.Data.GetProperty("resolution").GetProperty("status").GetString().Should().Be("undone");
        resolved.Data.GetProperty("resolution").GetProperty("result").GetString().Should().Be("Stopped.");
    }

    [Fact]
    public async Task The_stream_needs_the_plugins_key()
    {
        await using var fx = new HarnessFixture();

        using var client = fx.Client(key: null);
        (await client.GetAsync(HarnessRoutes.PersonEvents("user-1"))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }
}
