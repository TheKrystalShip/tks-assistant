using System.Net;
using System.Net.Http.Json;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Notices;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// What the harness owes a person (decision 0148): a notice for each ask that waits and each end of a run that has something
/// to say, kept in the harness's store until it is told or no longer needs telling, with the person's event stream saying
/// when one is due.
/// </summary>
public class NoticeTests
{
    private const string Una = "user-1";
    private static readonly AgentContractsJsonContext Json = AgentContractsJsonContext.Default;

    private static PluginProfile Profile() => Profiles.Kgsm(Profiles.Tool("server_action", ToolClasses.Write));

    private static NoticeBook BookOf(HarnessFixture fx) => fx.Services.GetRequiredService<NoticeBook>();

    private static async Task<NoticeList> DueAsync(HarnessFixture fx)
    {
        using var client = fx.Client();
        return (await client.GetFromJsonAsync(HarnessRoutes.Notices(Una), Json.NoticeList))!;
    }

    private static async Task<HttpStatusCode> TellAsync(HarnessFixture fx, string noticeId)
    {
        using var client = fx.Client();
        return (await client.PutAsync(HarnessRoutes.NoticeTold(Una, noticeId), null)).StatusCode;
    }

    private static Task<SseStream> FollowAsync(HarnessFixture fx) =>
        SseStream.OpenAsync(fx.Client(), new HttpRequestMessage(HttpMethod.Get, HarnessRoutes.PersonEvents(Una)));

    // A turn whose call asks the person; the stream, the turn, the ask and its request id.
    private static async Task<(SseStream Stream, string TurnId, string CallId, string RequestId)> AskingAsync(
        HarnessFixture fx, string hash, string messageId = "m1")
    {
        fx.Scheduler.Enqueue(Steps.Call(("server_action", """{"name":"valheim"}""")), Steps.Say("Done."));
        var stream = await fx.OpenTurnAsync(hash, prompt: "stop valheim", messageId: messageId);
        var (called, before) = await stream.UntilAsync(FrameTypes.ToolCalled);
        var turnId = before.First().Str("turnId")!;
        var callId = called.Str("callId")!;
        var asked = await fx.AskAsync(turnId, callId, new PermissionAskPost { Patterns = ["valheim"], Title = "Stop valheim", Summary = "Stop the server." });
        var decision = (await asked.Content.ReadFromJsonAsync(Json.PermissionDecision))!;
        decision.Effect.Should().Be(PermissionActions.Ask);
        return (stream, turnId, callId, decision.RequestId);
    }

    private static async Task ReplyAsync(HarnessFixture fx, string turnId, string requestId, string reply)
    {
        using var client = fx.Client();
        (await client.PostAsync(
            HarnessRoutes.PermissionReply(Una, turnId, requestId),
            JsonContent.Create(new PermissionReplyPost { Reply = reply }, Json.PermissionReplyPost))).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task An_ask_waiting_on_a_person_is_a_notice_the_stream_says_is_due_and_told_once_it_is_not_due_again()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile());
        await using var follower = await FollowAsync(fx);

        var (stream, turnId, _, requestId) = await AskingAsync(fx, hash);
        await using var open = stream;

        var due = (await follower.UntilAsync(FrameTypes.NoticeDue)).Found;
        (due.Str("noticeId"), due.Str("kind"), due.Str("turnId"), due.Str("conversationId")).Should().Be((requestId, "ask", turnId, "c1"));
        var notice = (await DueAsync(fx)).Notices.Should().ContainSingle().Subject;
        (notice.Id, notice.Agent, notice.Subject, notice.Kind, notice.ConversationId, notice.TurnId)
            .Should().Be((requestId, "kgsm", Una, NoticeKinds.Ask, "c1", turnId));
        notice.Request!.Title.Should().Be("Stop valheim");
        notice.NotBefore.Should().BeNull();
        notice.CreatedAt.Should().Be(fx.Clock.GetUtcNow());

        (await TellAsync(fx, requestId)).Should().Be(HttpStatusCode.NoContent);
        (await TellAsync(fx, requestId)).Should().Be(HttpStatusCode.NoContent, "recording a notice told again changes nothing");
        (await DueAsync(fx)).Notices.Should().BeEmpty("a notice told is not told again");
        (await TellAsync(fx, "no-such-notice")).Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_notice_belongs_to_its_person_and_its_agent()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile());
        var (stream, _, _, requestId) = await AskingAsync(fx, hash);
        await using var open = stream;

        using var client = fx.Client();
        (await client.GetFromJsonAsync(HarnessRoutes.Notices("someone-else"), Json.NoticeList))!.Notices.Should().BeEmpty();
        (await client.PutAsync(HarnessRoutes.NoticeTold("someone-else", requestId), null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        using var other = fx.Client("movies");
        (await other.GetFromJsonAsync(HarnessRoutes.Notices(Una), Json.NoticeList))!.Notices.Should().BeEmpty();
        (await DueAsync(fx)).Notices.Should().ContainSingle();
    }

    [Fact]
    public async Task An_ask_answered_before_it_is_told_is_never_due()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile());
        var (stream, turnId, callId, requestId) = await AskingAsync(fx, hash);
        await using var open = stream;
        (await DueAsync(fx)).Notices.Should().ContainSingle();

        await ReplyAsync(fx, turnId, requestId, PermissionReplies.Once);

        (await DueAsync(fx)).Notices.Should().BeEmpty();
        await fx.PostResultAsync(turnId, callId, new ToolResultPost { Text = "stopped" });
        await stream.ReadToEndAsync();
    }

    [Fact]
    public async Task An_ask_that_lapses_with_its_turn_is_never_due_and_its_frame_says_nobody_answered()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile());
        await using var follower = await FollowAsync(fx);
        var (stream, turnId, _, requestId) = await AskingAsync(fx, hash);
        await using var open = stream;
        (await DueAsync(fx)).Notices.Should().ContainSingle();

        using var client = fx.Client();
        (await client.DeleteAsync(HarnessRoutes.PersonTurnCancel(Una, turnId))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        await stream.ReadToEndAsync();

        var replied = (await follower.UntilAsync(FrameTypes.PermissionReplied)).Found;
        (replied.Str("requestId"), replied.Str("reply"), replied.Data.GetProperty("lapsed").GetBoolean()).Should().Be((requestId, "reject", true));
        (await DueAsync(fx)).Notices.Should().BeEmpty();
    }

    [Fact]
    public async Task Reading_the_conversation_is_opening_it_and_settles_what_the_harness_owed_there()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile());
        var (stream, _, _, _) = await AskingAsync(fx, hash);
        await using var open = stream;
        BookOf(fx).TurnEnded("kgsm", Una, "c1", "t_c1", TurnEndOutcomes.Ok, null);
        BookOf(fx).TurnEnded("kgsm", Una, "c2", "t_c2", TurnEndOutcomes.Ok, null);
        using var client = fx.Client();
        (await client.GetAsync(HarnessRoutes.ConversationSettings(Una, "c1"))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await DueAsync(fx)).Notices.Should().HaveCount(3, "a read of its settings opens nothing");

        (await client.GetAsync(HarnessRoutes.Conversation(Una, "c1"))).StatusCode.Should().Be(HttpStatusCode.OK);

        (await DueAsync(fx)).Notices.Select(n => n.Id).Should().Equal("t_c2");
    }

    [Fact]
    public async Task A_message_the_person_sends_into_the_conversation_is_opening_it()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile());
        var (stream, _, _, _) = await AskingAsync(fx, hash);
        await using var open = stream;
        (await DueAsync(fx)).Notices.Should().ContainSingle();

        await using var held = await fx.OpenTurnAsync(hash, messageId: "m2", prompt: "and then?");

        (await DueAsync(fx)).Notices.Should().BeEmpty();
    }

    [Fact]
    public async Task The_end_of_a_turn_nobody_was_following_is_a_notice_and_one_the_person_watched_is_not()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile());

        fx.Scheduler.Enqueue(Steps.Say("Away reply."));
        await using (var away = await fx.OpenTurnAsync(hash, messageId: "m1", conversation: "c1"))
            await away.ReadToEndAsync();
        var notice = (await DueAsync(fx)).Notices.Should().ContainSingle().Subject;
        (notice.Kind, notice.ConversationId, notice.Outcome, notice.NotBefore).Should().Be((NoticeKinds.TurnEnded, "c1", TurnEndOutcomes.Ok, null));
        notice.TurnId.Should().Be(notice.Id);

        await using (var surface = await FollowAsync(fx))
        {
            fx.Scheduler.Enqueue(Steps.Say("Watched reply."));
            await using var watched = await fx.OpenTurnAsync(hash, messageId: "m2", conversation: "c2");
            await watched.ReadToEndAsync();
        }

        (await DueAsync(fx)).Notices.Select(n => n.ConversationId).Should().Equal("c1");
    }

    [Fact]
    public async Task A_turn_the_person_cancelled_leaves_nothing_owed()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile());
        var (stream, turnId, _, _) = await AskingAsync(fx, hash);
        await using var open = stream;
        using var client = fx.Client();
        await client.DeleteAsync(HarnessRoutes.PersonTurnCancel(Una, turnId));
        await stream.ReadToEndAsync();

        (await DueAsync(fx)).Notices.Should().BeEmpty("the ask lapsed and a cancelled turn has nothing to tell");
    }

    [Fact]
    public async Task What_came_inside_quiet_hours_is_due_after_they_end_and_the_stream_says_so_then()
    {
        await using var fx = new HarnessFixture();
        await using var follower = await FollowAsync(fx);
        var book = BookOf(fx);
        var now = fx.Clock.GetUtcNow();
        var until = now.AddHours(4);

        book.TurnEnded("kgsm", Una, "c1", "t_held", TurnEndOutcomes.Ok, until);
        book.PublishDue(fx.Clock.GetUtcNow());
        (await DueAsync(fx)).Notices.Should().BeEmpty("the person's quiet hours have not ended");

        // A notice made now is due now; the frame of the held one has not come ahead of it.
        book.TurnEnded("kgsm", Una, "c2", "t_now", TurnEndOutcomes.Ok, null);
        (await follower.UntilAsync(FrameTypes.NoticeDue)).Found.Str("noticeId").Should().Be("t_now");

        fx.Clock.Advance(TimeSpan.FromHours(3));
        book.PublishDue(fx.Clock.GetUtcNow());
        (await DueAsync(fx)).Notices.Select(n => n.Id).Should().Equal("t_now");

        fx.Clock.Advance(TimeSpan.FromHours(1));
        book.PublishDue(fx.Clock.GetUtcNow());
        book.PublishDue(fx.Clock.GetUtcNow());
        var due = (await follower.UntilAsync(FrameTypes.NoticeDue)).Found;
        due.Str("noticeId").Should().Be("t_held");
        var notices = (await DueAsync(fx)).Notices;
        notices.Select(n => n.Id).Should().Equal("t_held", "t_now");
        notices.Single(n => n.Id == "t_held").NotBefore.Should().Be(until);
    }

    [Fact]
    public async Task The_time_a_notice_is_due_is_said_once()
    {
        await using var fx = new HarnessFixture();
        var book = BookOf(fx);
        book.TurnEnded("kgsm", Una, "c1", "t_held", TurnEndOutcomes.Ok, fx.Clock.GetUtcNow().AddHours(1));
        fx.Clock.Advance(TimeSpan.FromHours(2));

        book.PublishDue(fx.Clock.GetUtcNow()).Should().BeNull("nothing else waits on a time");
        await using var follower = await FollowAsync(fx);
        book.PublishDue(fx.Clock.GetUtcNow());
        book.TurnEnded("kgsm", Una, "c2", "t_marker", TurnEndOutcomes.Ok, null);

        var frames = new List<string?>
        {
            (await follower.UntilAsync(FrameTypes.NoticeDue)).Found.Str("noticeId"),
            (await follower.UntilAsync(FrameTypes.NoticeDue)).Found.Str("noticeId"),
        };
        frames.Should().Equal("t_held", "t_marker");
    }

    [Fact]
    public async Task What_a_harness_owes_survives_its_restart_and_an_ask_whose_turn_died_with_it_does_not()
    {
        await using var first = new HarnessFixture();
        var hash = await first.RegisterAsync(Profile());
        var (stream, _, _, requestId) = await AskingAsync(first, hash);
        await using var open = stream;
        var until = first.Clock.GetUtcNow().AddHours(1);
        BookOf(first).TurnEnded("kgsm", Una, "c7", "t_ended", TurnEndOutcomes.Ok, null);
        BookOf(first).TurnEnded("kgsm", Una, "c7", "t_held", TurnEndOutcomes.Error, until);
        (await DueAsync(first)).Notices.Select(n => n.Id).Should().Equal(requestId, "t_ended");

        // A harness started on the same database: the notices are in it, and the ask's turn is not.
        await using var second = new HarnessFixture(new Dictionary<string, string?>
        {
            ["Conversation:DatabasePath"] = Path.Combine(first.Root, "state.db"),
        });

        (await DueAsync(second)).Notices.Select(n => n.Id).Should().Equal("t_ended");
        second.Clock.Advance(TimeSpan.FromHours(2));
        var held = (await DueAsync(second)).Notices.Should().HaveCount(2).And.Subject.Last();
        (held.Id, held.Outcome, held.NotBefore).Should().Be(("t_held", TurnEndOutcomes.Error, until));
        BookOf(second).PublishDue(second.Clock.GetUtcNow());
        using var client = second.Client();
        (await client.PutAsync(HarnessRoutes.NoticeTold(Una, "t_ended"), null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        first.Clock.Advance(TimeSpan.FromHours(2));
        (await DueAsync(first)).Notices.Select(n => n.Id).Should().Equal("t_held");
    }
}
