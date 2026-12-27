using System.Net;
using System.Net.Http.Json;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Turns;
using TheKrystalShip.Testing;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// What a page is told of a turn it did not begin, of one it left, and of what happens to its person elsewhere; and what becomes of a
/// turn, a call and an ask that nobody is there for any more.
/// </summary>
public class FollowingTests
{
    private const string Una = "user-1";

    // ---- a turn -------------------------------------------------------------------------------

    [Fact]
    public async Task A_turn_whose_page_left_runs_to_its_end_and_a_page_opened_later_is_told_it_whole()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Call(("get_status", """{"name":"terraria-1"}""")), Steps.Say("It is running.", pieces: 4));
        var left = await fx.OpenTurnAsync(hash);
        var called = await left.CalledAsync();
        await left.DisposeAsync();

        left.Answer(called, "running").Should().BeNull();
        await using var back = await fx.PageAsync();
        var told = await (await back.ShowAsync(left.Id)).EndedAsync();

        (told.Calls.Single().Tool, told.Calls.Single().Text).Should().Be(("get_status", "running"));
        (told.Reply, told.StopReason).Should().Be(("It is running.", "end_turn"));
    }

    [Fact]
    public async Task Two_pages_on_one_turn_are_told_the_same_and_the_answer_of_one_ends_the_ask_of_both()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm(Profiles.Tool("server_action", ToolClasses.Write)));
        fx.Scheduler.Enqueue(Steps.Call(("server_action", """{"name":"valheim"}""")), Steps.Say("Stopped."));
        await using var here = await fx.OpenTurnAsync(hash);
        var called = await here.CalledAsync();
        await using var other = await fx.PageAsync();
        var there = await other.ShowAsync(here.Id);
        await fx.AskAsync(here.Id, called.CallId, new PermissionAskPost { Patterns = ["valheim"], Title = "Stop valheim" });
        await here.AskedAsync();

        await there.ReplyAsync(await there.AskedAsync(), PermissionReplies.Once);

        (await here.RepliedAsync()).Reply.Reply.Should().Be(PermissionReplies.Once);
        (await here.UntilAsync(t => t.Asks[0].Withdrawn)).Asks.Should().ContainSingle("the buttons of the page that did not answer are taken away");
        here.Answer(called, "stopped").Should().BeNull();
        (await there.EndedAsync()).Reply.Should().Be((await here.EndedAsync()).Reply).And.Be("Stopped.");
    }

    [Fact]
    public async Task An_answer_given_twice_counts_once_and_the_late_one_changes_nothing()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm(Profiles.Tool("server_action", ToolClasses.Write)));
        fx.Scheduler.Enqueue(Steps.Call(("server_action", """{"name":"valheim"}""")), Steps.Say("Stopped."));
        await using var turn = await fx.OpenTurnAsync(hash);
        var called = await turn.CalledAsync();
        await fx.AskAsync(turn.Id, called.CallId, new PermissionAskPost { Patterns = ["valheim"], Title = "Stop valheim" });
        var ask = await turn.AskedAsync();

        await turn.ReplyAsync(ask, PermissionReplies.Once);
        await turn.ReplyAsync(ask, PermissionReplies.Reject);
        turn.Answer(called, "stopped").Should().BeNull();
        var told = await turn.EndedAsync();

        told.Calls.Single().Replies.Select(r => r.Reply).Should().Equal(PermissionReplies.Once);
        told.Reply.Should().Be("Stopped.", "the connection stands after an answer nobody waits for");
    }

    [Fact]
    public async Task A_stop_ends_the_model_s_work_and_the_calls_it_waits_on_and_a_late_result_is_refused()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fx.Scheduler.Enqueue(Steps.Hang(cancelled), Steps.Call(("get_status", """{"name":"x"}""")));
        await using var thinking = await fx.OpenTurnAsync(hash);
        await fx.Scheduler.WaitForRequestsAsync(1);

        await thinking.StopAsync();

        (await thinking.EndedAsync()).StopReason.Should().Be("cancelled");
        await cancelled.Task.WaitAsync(Eventually.Ceiling);

        await using var calling = await fx.OpenTurnAsync(hash, messageId: "m2");
        var called = await calling.CalledAsync();
        await calling.StopAsync();
        (await calling.EndedAsync()).StopReason.Should().Be("cancelled");
        calling.Answer(called, "late")!.Error.Should().Be(HarnessErrors.CallClosed);

        // Stopping what has ended, or what never was, breaks nothing.
        await calling.StopAsync();
        await calling.Page.Surface.StopAsync(new AcpToldTurn("t_unknown", "c1"), CancellationToken.None);
        fx.Scheduler.Enqueue(Steps.Say("Still here."));
        (await (await calling.Page.SayAsync("hello?")).EndedAsync()).Reply.Should().Be("Still here.");
    }

    [Fact]
    public async Task A_turn_that_did_more_than_is_kept_is_shown_from_what_is_and_its_reply_is_whole_all_the_same()
    {
        await using var fx = new HarnessFixture(new Dictionary<string, string?> { ["Harness:MaxTurnEvents"] = "5" });
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Say("one two three four five six seven", pieces: 20));
        await using var live = await fx.OpenTurnAsync(hash);
        await live.EndedAsync();

        await using var late = await fx.PageAsync();
        var told = await (await late.ShowAsync(live.Id)).EndedAsync();

        told.Updates.Count(u => u.SessionUpdate == "agent_message_chunk").Should().BeLessThan(20);
        told.Reply.Should().Be("one two three four five six seven", "the end says the reply whenever it is not what was written");
    }

    [Fact]
    public async Task A_turn_that_is_over_is_forgotten_after_a_while_and_its_message_may_be_sent_anew()
    {
        await using var fx = new HarnessFixture(new Dictionary<string, string?> { ["Harness:LogRetention"] = "00:00:00.3" });
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await using var once = await fx.OpenTurnAsync(hash, messageId: "once");
        await once.EndedAsync();

        await Eventually.Holds(async () =>
        {
            await using var late = await fx.PageAsync();
            return (await (await late.ShowAsync(once.Id)).EndedAsync()).End.Code == "assistant_failed";
        }, "the turn is forgotten");
        await using var again = await fx.OpenTurnAsync(hash, messageId: "once");
        again.Id.Should().NotBe(once.Id);
    }

    // ---- the person ---------------------------------------------------------------------------

    [Fact]
    public async Task A_page_that_follows_the_person_is_told_what_stands_and_then_what_happens_on_the_others()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm(Profiles.Tool("server_action", ToolClasses.Write)));
        fx.Scheduler.Enqueue(Steps.Call(("server_action", """{"name":"valheim"}""")), Steps.Say("Stopped."));
        await using var turn = await fx.OpenTurnAsync(hash, prompt: "stop valheim");
        var called = await turn.CalledAsync();
        await fx.AskAsync(turn.Id, called.CallId, new PermissionAskPost { Patterns = ["valheim"], Title = "Stop valheim" });
        await turn.AskedAsync();

        await using var page = await fx.PageAsync();
        var standing = await page.FollowAsync();

        standing.Turns.Select(t => (t.TurnId, t.ConversationId, t.Prompt)).Should().Equal((turn.Id, "c1", "stop valheim"));
        standing.Asks.Select(a => (a.TurnId, a.Request.Title)).Should().Equal((turn.Id, "Stop valheim"));
        standing.Voice.Should().BeNull();

        await turn.ReplyAsync(turn.Told.Asks[0], PermissionReplies.Once);
        (await page.HappenedAsync<PermissionRepliedEvent>()).Reply.Should().Be(PermissionReplies.Once);
        turn.Answer(called, "stopped").Should().BeNull();
        (await page.HappenedAsync<TurnEndedEvent>()).TurnId.Should().Be(turn.Id);
        (await HarnessFixture.RefusedAsync(page.FollowAsync)).Status.Should().BeNull("a page follows its person once");
    }

    [Fact]
    public async Task Another_persons_events_and_another_agents_are_not_told()
    {
        await using var fx = new HarnessFixture();
        var kgsm = await fx.RegisterAsync(Profiles.Kgsm());
        var movies = await fx.RegisterAsync(Profiles.Kgsm() with { Id = "movies" }, "movies");
        await using var page = await fx.FollowAsync();

        await using (var theirs = await fx.OpenTurnAsync(kgsm, messageId: "a", conversation: "theirs", subject: "user-2"))
            await theirs.EndedAsync();
        await using (var elsewhere = await fx.OpenTurnAsync(movies, messageId: "b", conversation: "elsewhere", agent: "movies"))
            await elsewhere.EndedAsync();
        await using (var own = await fx.OpenTurnAsync(kgsm, messageId: "c", conversation: "own"))
            await own.EndedAsync();

        await page.HappenedAsync<TurnEndedEvent>();
        page.Surface.HappenedSoFar.OfType<TurnStartedEvent>().Select(t => t.ConversationId).Should().Equal("own");
    }

    [Fact]
    public async Task What_changes_a_conversation_elsewhere_is_told_its_settings_in_the_protocol_s_own_words()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await using var page = await fx.FollowAsync();
        await using (var turn = await page.SayAsync("hello"))
            await turn.EndedAsync();
        (await page.HappenedAsync<ConversationUpdatedEvent>()).Should().Match<ConversationUpdatedEvent>(
            u => u.ConversationId == "c1" && u.Change == ConversationChanges.Turn);

        using var client = fx.Client();
        (await client.PostAsJsonAsync(
            HarnessRoutes.Command("think"), new CommandRequest { Subject = Una, ConversationId = "c1", Argument = "on" },
            AgentContractsJsonContext.Default.CommandRequest)).StatusCode.Should().Be(HttpStatusCode.OK);

        await Eventually.Holds(
            () => page.Surface.Settings.GetValueOrDefault("c1")?.FirstOrDefault(o => o.ConfigId == "think")?.CurrentValue?.Text == "true",
            "the switch is told where the conversation is open");
        page.Surface.HappenedSoFar.Select(e => e.GetType().Name).Should().NotContain("SwitchesChanged");

        await fx.DeleteConversationAsync(Una, "c1");
        (await page.HappenedAsync<ConversationDeletedEvent>()).ConversationId.Should().Be("c1");
    }

    [Fact]
    public async Task A_change_made_and_then_undone_reaches_a_page_that_is_not_on_the_turn()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm(Profiles.Tool("start_server", ToolClasses.Reversible)));
        await using var page = await fx.FollowAsync();
        fx.Scheduler.Enqueue(Steps.Call(("start_server", """{"name":"x"}""")), Steps.Say("Started it."));
        await using var turn = await fx.OpenTurnAsync(hash);
        turn.Answer(await turn.CalledAsync(), new ToolResultPost
        {
            Text = "Started.",
            Pending = new PendingConfirmation { Handle = "h1", Kind = ConfirmationKinds.Change, Verb = "start", Subject = "Ketchup", Target = "Ketchup", Summary = "Started it." },
        }).Should().BeNull();

        var pending = await page.HappenedAsync<ConfirmationPendingEvent>();
        (pending.Confirmation.Handle, pending.ConversationId).Should().Be(("h1", "c1"));

        await fx.RecordChangeAsync("c1", "h1", ConfirmationStatuses.Undone, "Stopped.");
        var resolved = await page.HappenedAsync<ConfirmationResolvedEvent>();
        (resolved.Handle, resolved.Resolution.Status, resolved.Resolution.Result).Should().Be(("h1", "undone", "Stopped."));
    }

    [Fact]
    public async Task A_reader_that_missed_more_than_is_kept_is_told_so_and_never_goes_on_as_if_it_had_not()
    {
        await using var fx = new HarnessFixture(new Dictionary<string, string?> { ["Harness:MaxPersonEvents"] = "3" });
        var harness = new Acp.PersonHarness(
            fx.Core, "kgsm", new AcpOpening { Subject = Una, DisplayName = "Una", Surface = true },
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        var (_, next) = harness.StandingOf(CancellationToken.None);
        for (var n = 1; n <= 5; n++)
            fx.Core.EventsOf("kgsm", Una).Add(new ConversationDeletedEvent { ConversationId = $"c{n}" });

        var read = async () =>
        {
            await foreach (var _ in next)
            {
            }
        };

        await read.Should().ThrowAsync<Acp.EventsLostException>();
    }

    // ---- what a connection may send ------------------------------------------------------------

    [Theory]
    [InlineData("""{"jsonrpc":"2.0","id":7,"method":"_thekrystalship.com/nothing","params":{}}""", "-32601")]
    [InlineData("""{"jsonrpc":"2.0","id":7,"method":"_thekrystalship.com/voice/hear","params":{"text":5}}""", "-32602")]
    [InlineData("""{"jsonrpc":"2.0","id":7,"method":"_thekrystalship.com/ask/reply"}""", "-32602")]
    [InlineData("""{"jsonrpc":"2.0","id":7,"method":"session/prompt","params":{"sessionId":"a/b","prompt":[{"type":"text","text":"x"}]}}""", "bad-request")]
    public async Task What_cannot_be_read_is_an_error_of_its_own_and_the_connection_goes_on(string message, string error)
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await using var page = await fx.PageAsync();

        (await page.AnswerToAsync(message, 7)).Should().Contain(error);

        fx.Scheduler.Enqueue(Steps.Say("Still here."));
        (await (await page.SayAsync("hello")).EndedAsync()).Reply.Should().Be("Still here.");
    }
}
