using System.Net;
using System.Net.Http.Json;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Permissions;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// Permission over the protocol (decisions 0110 and 0114): a running call asks, the harness evaluates the rules and
/// answers at once or puts the ask to the person, and the person's answer reaches the call and the model.
/// </summary>
public class PermissionTests
{
    private static readonly AgentContractsJsonContext Json = AgentContractsJsonContext.Default;

    private static PluginProfile Profile(params PermissionRule[] rules) =>
        Profiles.Kgsm(Profiles.Tool("server_action", ToolClasses.Write), Profiles.Tool("get_status"))
            with { Permissions = rules.Length > 0 ? rules : null };

    private static PermissionRule Rule(string permission, string pattern, string action) =>
        new() { Permission = permission, Pattern = pattern, Action = action };

    private static PermissionAskPost Stop(string server = "valheim") => new()
    {
        Patterns = [server],
        Title = $"Stop {server}",
        Summary = $"Stop the {server} server.",
    };

    private static async Task<(HttpStatusCode Status, PermissionDecision? Decision)> AskAsync(
        HarnessFixture fx, string turnId, string callId, PermissionAskPost ask)
    {
        var response = await fx.AskAsync(turnId, callId, ask);
        return (response.StatusCode, response.IsSuccessStatusCode ? await response.Content.ReadFromJsonAsync(Json.PermissionDecision) : null);
    }

    private static async Task<HttpResponseMessage> ReplyAsync(
        HarnessFixture fx, string turnId, string requestId, string reply, string? message = null, string subject = "user-1",
        string? source = null)
    {
        using var client = fx.Client();
        return await client.PostAsync(
            HarnessRoutes.PermissionReply(subject, turnId, requestId),
            JsonContent.Create(new PermissionReplyPost { Reply = reply, Message = message, Source = source }, Json.PermissionReplyPost));
    }

    // Opens a turn that calls server_action and returns the turn, the call and the stream.
    private static Task<(SseStream Stream, string TurnId, string CallId)> CallAsync(HarnessFixture fx, string hash, params ModelStep[] after) =>
        CallAsync(fx, hash, "m1", after);

    private static async Task<(SseStream Stream, string TurnId, string CallId)> CallAsync(
        HarnessFixture fx, string hash, string messageId, params ModelStep[] after)
    {
        fx.Scheduler.Enqueue([Steps.Call(("server_action", """{"name":"valheim"}""")), .. after]);
        var stream = await fx.OpenTurnAsync(hash, prompt: "stop valheim", messageId: messageId);
        var (called, before) = await stream.UntilAsync(FrameTypes.ToolCalled);
        return (stream, before.First().Str("turnId")!, called.Str("callId")!);
    }

    [Fact]
    public async Task An_ask_put_again_because_what_the_person_saw_changed_says_so_on_its_frame()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile());
        var (stream, turnId, callId) = await CallAsync(fx, hash, Steps.Say("Valheim is stopped."));
        await using var open = stream;

        await AskAsync(fx, turnId, callId, Stop() with { Reasked = true });

        var (asked, _) = await stream.UntilAsync(FrameTypes.PermissionAsked);
        asked.Data.GetProperty("request").GetProperty("reasked").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task An_ask_no_rule_decides_is_put_to_the_person_and_their_answer_reaches_the_call_and_the_record()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile());
        await using var follower = await SseStream.OpenAsync(fx.Client(), new HttpRequestMessage(HttpMethod.Get, HarnessRoutes.PersonEvents("user-1")));
        var (stream, turnId, callId) = await CallAsync(fx, hash, Steps.Say("Valheim is stopped."));
        await using var open = stream;

        var (status, decision) = await AskAsync(fx, turnId, callId, Stop());

        status.Should().Be(HttpStatusCode.OK);
        decision!.Effect.Should().Be(PermissionActions.Ask);
        var (asked, _) = await stream.UntilAsync(FrameTypes.PermissionAsked);
        var request = asked.Data.GetProperty("request");
        request.GetProperty("requestId").GetString().Should().Be(decision.RequestId);
        request.GetProperty("callId").GetString().Should().Be(callId);
        request.GetProperty("permission").GetString().Should().Be("server_action", "the permission is the tool's name when the ask names none");
        request.GetProperty("title").GetString().Should().Be("Stop valheim");
        var told = (await follower.UntilAsync(FrameTypes.PermissionAsked)).Found;
        told.Str("turnId").Should().Be(turnId);
        told.Str("conversationId").Should().Be("c1");

        (await ReplyAsync(fx, turnId, decision.RequestId, PermissionReplies.Once)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var (replied, _) = await stream.UntilAsync(FrameTypes.PermissionReplied);
        replied.Str("callId").Should().Be(callId);
        replied.Str("reply").Should().Be(PermissionReplies.Once);
        (await fx.PostResultAsync(turnId, callId, new ToolResultPost { Text = "valheim stopped" })).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await stream.ReadToEndAsync()).Last().Str("text").Should().Be("Valheim is stopped.");
        fx.Scheduler.Requests.Last().Messages.Should().Contain(m => m.Role == LlmRole.Tool && m.Content == "valheim stopped");
        using var client = fx.Client();
        var history = (await client.GetFromJsonAsync(HarnessRoutes.Conversation("user-1", "c1"), Json.ConversationHistory))!;
        var recorded = history.Entries.Single().Turn!.Tools.Single().Permission!;
        recorded.Reply.Should().Be(PermissionReplies.Once);
        recorded.Request.Title.Should().Be("Stop valheim");
    }

    [Fact]
    public async Task An_answer_records_the_surface_it_came_from_on_both_streams_and_in_the_history()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile());
        await using var follower = await SseStream.OpenAsync(fx.Client(), new HttpRequestMessage(HttpMethod.Get, HarnessRoutes.PersonEvents("user-1")));
        var (stream, turnId, callId) = await CallAsync(fx, hash, Steps.Say("Valheim is stopped."));
        await using var open = stream;
        var (_, decision) = await AskAsync(fx, turnId, callId, Stop());

        fx.Clock.Advance(TimeSpan.FromMinutes(5));
        var answeredAt = fx.Clock.GetUtcNow();
        (await ReplyAsync(fx, turnId, decision!.RequestId, PermissionReplies.Once, source: "  Cinema ")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await stream.UntilAsync(FrameTypes.PermissionReplied)).Found.Str("source").Should().Be("Cinema");
        var told = (await follower.UntilAsync(FrameTypes.PermissionReplied)).Found;
        told.Str("source").Should().Be("Cinema");
        told.Data.GetProperty("repliedAt").GetDateTimeOffset().Should().Be(answeredAt);
        await fx.PostResultAsync(turnId, callId, new ToolResultPost { Text = "valheim stopped" });
        await stream.ReadToEndAsync();
        using var client = fx.Client();
        var history = (await client.GetFromJsonAsync(HarnessRoutes.Conversation("user-1", "c1"), Json.ConversationHistory))!;
        history.Entries.Single().Turn!.Tools.Single().Permission!.Should().BeEquivalentTo(new { Source = "Cinema", RepliedAt = (DateTimeOffset?)answeredAt }, o => o.ExcludingMissingMembers());
    }

    [Fact]
    public async Task An_answer_from_a_notification_says_so_and_one_that_names_no_source_records_none()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile());
        var (first, turnId, callId) = await CallAsync(fx, hash, Steps.Say("Stopped."));
        await using (first)
        {
            var (_, decision) = await AskAsync(fx, turnId, callId, Stop());
            await ReplyAsync(fx, turnId, decision!.RequestId, PermissionReplies.Once, source: AnswerSources.Notification);
            (await first.UntilAsync(FrameTypes.PermissionReplied)).Found.Str("source").Should().Be("a notification");
            await fx.PostResultAsync(turnId, callId, new ToolResultPost { Text = "stopped" });
            await first.ReadToEndAsync();
        }

        var (second, secondTurn, secondCall) = await CallAsync(fx, hash, "m2", Steps.Say("Stopped."));
        await using (second)
        {
            var (_, decision) = await AskAsync(fx, secondTurn, secondCall, Stop());
            await ReplyAsync(fx, secondTurn, decision!.RequestId, PermissionReplies.Once);
            (await second.UntilAsync(FrameTypes.PermissionReplied)).Found.Data.TryGetProperty("source", out _).Should().BeFalse();
            await fx.PostResultAsync(secondTurn, secondCall, new ToolResultPost { Text = "stopped" });
            await second.ReadToEndAsync();
        }

        using var client = fx.Client();
        var history = (await client.GetFromJsonAsync(HarnessRoutes.Conversation("user-1", "c1"), Json.ConversationHistory))!;
        history.Entries.Select(e => e.Turn!.Tools.Single().Permission!.Source).Should().Equal("a notification", null);
    }

    [Fact]
    public async Task A_source_longer_than_the_bound_is_refused()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile());
        var (stream, turnId, callId) = await CallAsync(fx, hash, Steps.Say("Stopped."));
        await using var open = stream;
        var (_, decision) = await AskAsync(fx, turnId, callId, Stop());

        (await ReplyAsync(fx, turnId, decision!.RequestId, PermissionReplies.Once, source: new string('x', AnswerSources.MaxLength + 1)))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ReplyAsync(fx, turnId, decision.RequestId, PermissionReplies.Once, source: new string('x', AnswerSources.MaxLength)))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        await fx.PostResultAsync(turnId, callId, new ToolResultPost { Text = "stopped" });
        await stream.ReadToEndAsync();
    }

    [Fact]
    public async Task A_conversations_rule_changes_are_in_its_history_in_order_among_its_turns()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Offering());
        fx.Scheduler.Enqueue(Steps.Say("One."));
        await using (var one = await fx.OpenTurnAsync(hash, messageId: "m1"))
            await one.ReadToEndAsync();

        fx.Clock.Advance(TimeSpan.FromMinutes(1));
        await SetRuleAsync(fx, "server_action", true);
        fx.Clock.Advance(TimeSpan.FromMinutes(1));
        await SetRuleAsync(fx, ConversationRules.EveryAsk, true);
        fx.Clock.Advance(TimeSpan.FromMinutes(1));
        await SetRuleAsync(fx, "server_action", false);
        fx.Clock.Advance(TimeSpan.FromMinutes(1));
        fx.Scheduler.Enqueue(Steps.Say("Two."));
        await using (var two = await fx.OpenTurnAsync(hash, messageId: "m2"))
            await two.ReadToEndAsync();
        await SetRuleAsync(fx, "server_action", true, conversation: "c2");

        using var client = fx.Client();
        var history = (await client.GetFromJsonAsync(HarnessRoutes.Conversation("user-1", "c1"), Json.ConversationHistory))!;

        history.Entries.Select(e => e.Kind).Should().Equal(
            HistoryEntryKinds.Turn, HistoryEntryKinds.Rule, HistoryEntryKinds.Rule, HistoryEntryKinds.Rule, HistoryEntryKinds.Turn);
        var rules = history.Entries.Where(e => e.Kind == HistoryEntryKinds.Rule).ToList();
        rules.Select(e => (e.Rule!.Permission, e.Rule.Title, e.Rule.Allowed)).Should().Equal(
            ("server_action", "Start and stop servers", true),
            (ConversationRules.EveryAsk, "", true),
            ("server_action", "Start and stop servers", false));
        rules.Select(e => e.CreatedAt).Should().BeInAscendingOrder().And.OnlyHaveUniqueItems();
        rules.Should().OnlyContain(e => e.Turn == null && e.RecordId == 0);
        var review = (await client.GetFromJsonAsync(HarnessRoutes.Conversation("user-1", "c2"), Json.ConversationHistory))!;
        review.Entries.Should().ContainSingle().Which.Rule!.Allowed.Should().BeTrue("a conversation's rules are its own");
    }

    [Fact]
    public void A_call_waiting_on_its_ask_is_never_idle()
    {
        var call = new Turns.ToolCall("call_1", "server_action", default, TimeSpan.FromSeconds(1))
        {
            LastActivityMs = Environment.TickCount64 - 60_000,
        };
        call.IdleMs.Should().BeGreaterThan(1000, "a call nobody answered for a minute is idle");

        call.Asking = true;

        call.IdleMs.Should().Be(0, "its timeout does not run while the person decides");
    }

    [Fact]
    public async Task A_rejection_without_feedback_tells_the_model_the_person_said_no_and_ends_the_turn()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile());
        var (stream, turnId, callId) = await CallAsync(fx, hash, Steps.Say("never asked"));
        await using var open = stream;
        var (_, decision) = await AskAsync(fx, turnId, callId, Stop());

        await ReplyAsync(fx, turnId, decision!.RequestId, PermissionReplies.Reject);
        await fx.PostResultAsync(turnId, callId, new ToolResultPost { Text = "The server_action call was not allowed (reject).", IsError = true });

        var rest = await stream.ReadToEndAsync();
        rest.Should().Contain(f => f.Type == FrameTypes.ToolFailed && f.Str("text")!.EndsWith(PermissionRules.Rejected));
        rest.Last().Type.Should().Be(FrameTypes.TurnFinal);
        fx.Scheduler.Requests.Should().ContainSingle("the turn ends on the rejection, as OpenCode's loop stops");
    }

    [Fact]
    public async Task A_rejection_with_feedback_is_what_the_model_reads_and_the_turn_goes_on()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile());
        var (stream, turnId, callId) = await CallAsync(fx, hash, Steps.Say("I left it running."));
        await using var open = stream;
        var (_, decision) = await AskAsync(fx, turnId, callId, Stop());

        await ReplyAsync(fx, turnId, decision!.RequestId, PermissionReplies.Reject, "people are playing");
        await fx.PostResultAsync(turnId, callId, new ToolResultPost { Text = "not allowed", IsError = true });

        (await stream.ReadToEndAsync()).Last().Str("text").Should().Be("I left it running.");
        fx.Scheduler.Requests.Last().Messages.Should().Contain(m =>
            m.Role == LlmRole.Tool && m.Content.EndsWith(PermissionRules.Corrected("people are playing")));
    }

    [Fact]
    public async Task The_same_call_made_again_after_the_person_said_no_is_not_put_to_them_and_the_model_answers_without_tools()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile());
        var (stream, turnId, callId) = await CallAsync(
            fx, hash, Steps.Call(("server_action", """{"name":"valheim"}""")), Steps.Say("I left Valheim running."));
        await using var open = stream;
        var (_, decision) = await AskAsync(fx, turnId, callId, Stop());
        await ReplyAsync(fx, turnId, decision!.RequestId, PermissionReplies.Reject, "not now");
        await fx.PostResultAsync(turnId, callId, new ToolResultPost { Text = "not allowed", IsError = true });

        var (again, _) = await stream.UntilAsync(FrameTypes.ToolCalled);
        var againId = again.Str("callId")!;
        var (_, second) = await AskAsync(fx, turnId, againId, Stop());
        second!.Effect.Should().Be(PermissionActions.Deny, "the person already said no to this exact call");
        await fx.PostResultAsync(turnId, againId, new ToolResultPost { Text = "not allowed", IsError = true });

        var rest = await stream.ReadToEndAsync();
        rest.Should().NotContain(f => f.Type == FrameTypes.PermissionAsked);
        rest.Should().Contain(f => f.Type == FrameTypes.ToolFailed && f.Str("text")!.EndsWith(PermissionRules.RejectedAgain));
        rest.Last().Str("text").Should().Be("I left Valheim running.");
        fx.Scheduler.Requests.Should().HaveCount(3);
        fx.Scheduler.Requests.Last().Options!.ToolChoice.Should().Be("none", "the model answers the person instead of calling again");
    }

    [Fact]
    public async Task The_profiles_default_allows_without_asking()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile(Rule("server_action", "*", PermissionActions.Allow)));
        var (stream, turnId, callId) = await CallAsync(fx, hash, Steps.Say("Stopped."));
        await using var open = stream;

        var (_, decision) = await AskAsync(fx, turnId, callId, Stop());

        decision!.Effect.Should().Be(PermissionActions.Allow);
        await fx.PostResultAsync(turnId, callId, new ToolResultPost { Text = "stopped" });
        (await stream.ReadToEndAsync()).Should().NotContain(f => f.Type == FrameTypes.PermissionAsked);
    }

    [Fact]
    public async Task Always_saves_an_approval_that_lets_the_next_ask_through_and_the_person_can_remove_it()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile());
        var (first, turnId, callId) = await CallAsync(fx, hash, Steps.Say("Stopped."));
        await using (first)
        {
            var (_, decision) = await AskAsync(fx, turnId, callId, Stop());
            await ReplyAsync(fx, turnId, decision!.RequestId, PermissionReplies.Always);
            await fx.PostResultAsync(turnId, callId, new ToolResultPost { Text = "stopped" });
            await first.ReadToEndAsync();
        }

        using var client = fx.Client();
        var list = (await client.GetFromJsonAsync(HarnessRoutes.Permissions("user-1"), Json.PermissionList))!;
        var saved = list.Approvals.Should().ContainSingle().Subject;
        saved.Permission.Should().Be("server_action");
        saved.Pattern.Should().Be("valheim");
        saved.Title.Should().Be("Stop valheim");

        var (second, turn2, call2) = await CallAsync(fx, hash, "m2", Steps.Say("Stopped again."));
        await using (second)
        {
            (await AskAsync(fx, turn2, call2, Stop())).Decision!.Effect.Should().Be(PermissionActions.Allow);
            (await AskAsync(fx, turn2, call2, Stop())).Status.Should().Be(HttpStatusCode.OK, "an allowed ask leaves the call free to ask again");
            await fx.PostResultAsync(turn2, call2, new ToolResultPost { Text = "stopped" });
            await second.ReadToEndAsync();
        }

        (await client.DeleteAsync(HarnessRoutes.Approval("user-1", saved.Id))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.GetFromJsonAsync(HarnessRoutes.Permissions("user-1"), Json.PermissionList))!.Approvals.Should().BeEmpty();
        (await client.DeleteAsync(HarnessRoutes.Approval("user-1", saved.Id))).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    // A profile whose server_action asks and is offered as a rule of a conversation.
    private static PluginProfile Offering() =>
        Profile(new PermissionRule { Permission = "server_action", Pattern = "*", Action = PermissionActions.Ask, Title = "Start and stop servers" });

    private static async Task<ConversationRuleList> SetRuleAsync(
        HarnessFixture fx, string permission, bool allowed, string conversation = "c1", HttpStatusCode expect = HttpStatusCode.OK)
    {
        using var client = fx.Client();
        var response = await client.PostAsync(
            HarnessRoutes.ConversationRules("user-1", conversation),
            JsonContent.Create(new ConversationRulePost { Permission = permission, Allowed = allowed }, Json.ConversationRulePost));
        response.StatusCode.Should().Be(expect);
        return response.IsSuccessStatusCode ? (await response.Content.ReadFromJsonAsync(Json.ConversationRuleList))! : new();
    }

    [Fact]
    public async Task A_conversation_offers_each_default_that_asks_under_a_title_and_every_ask()
    {
        await using var fx = new HarnessFixture();
        await fx.RegisterAsync(Profile(
            new PermissionRule { Permission = "server_action", Pattern = "*", Action = PermissionActions.Ask, Title = "Start and stop servers" },
            new PermissionRule { Permission = "remove_server", Pattern = "*", Action = PermissionActions.Ask },
            new PermissionRule { Permission = "get_status", Pattern = "*", Action = PermissionActions.Allow, Title = "Read status" }));

        using var client = fx.Client();
        var rules = (await client.GetFromJsonAsync(HarnessRoutes.ConversationRules("user-1", "c1"), Json.ConversationRuleList))!.Rules;

        rules.Select(r => r.Permission).Should().Equal("server_action", ConversationRules.EveryAsk);
        rules[0].Title.Should().Be("Start and stop servers");
        rules.Should().OnlyContain(r => !r.Allowed && r.ChangedAt == null);
        await SetRuleAsync(fx, "remove_server", true, expect: HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_rule_the_conversation_allows_lets_its_asks_through_recorded_as_allowed_here_and_no_other_conversations()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Offering());
        await using var follower = await SseStream.OpenAsync(fx.Client(), new HttpRequestMessage(HttpMethod.Get, HarnessRoutes.PersonEvents("user-1")));

        var set = await SetRuleAsync(fx, "server_action", true);
        set.Rules.Single(r => r.Permission == "server_action").Allowed.Should().BeTrue();
        var told = (await follower.UntilAsync(FrameTypes.ConversationRules)).Found;
        told.Str("conversationId").Should().Be("c1");

        var (stream, turnId, callId) = await CallAsync(fx, hash, Steps.Say("Stopped."));
        await using (stream)
        {
            (await AskAsync(fx, turnId, callId, Stop())).Decision!.Effect.Should().Be(PermissionActions.Allow);
            await fx.PostResultAsync(turnId, callId, new ToolResultPost { Text = "stopped" });
            var frames = await stream.ReadToEndAsync();
            frames.Single(f => f.Type == FrameTypes.ToolSuccess).Data.GetProperty("allowedHere").GetBoolean().Should().BeTrue();
        }

        using var client = fx.Client();
        var history = (await client.GetFromJsonAsync(HarnessRoutes.Conversation("user-1", "c1"), Json.ConversationHistory))!;
        history.Entries.Single(e => e.Kind == HistoryEntryKinds.Turn).Turn!.Tools.Single().Permission!.Reply.Should().Be(PermissionOutcome.Here);
        (await client.GetFromJsonAsync(HarnessRoutes.ConversationRules("user-1", "c2"), Json.ConversationRuleList))!
            .Rules.Should().OnlyContain(r => !r.Allowed, "a conversation's rules are its own");
    }

    [Fact]
    public async Task Allowing_every_ask_lets_a_waiting_ask_go_on_and_a_deny_still_wins()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile(Rule("server_action", "ketchup", PermissionActions.Deny)));
        var (stream, turnId, callId) = await CallAsync(fx, hash, Steps.Say("Stopped."));
        await using (stream)
        {
            var (_, decision) = await AskAsync(fx, turnId, callId, Stop());
            decision!.Effect.Should().Be(PermissionActions.Ask);

            await SetRuleAsync(fx, ConversationRules.EveryAsk, true);

            var (replied, _) = await stream.UntilAsync(FrameTypes.PermissionReplied);
            replied.Str("reply").Should().Be(PermissionReplies.Once);
            (await AskAsync(fx, turnId, callId, Stop("ketchup"))).Decision!.Effect.Should().Be(PermissionActions.Deny);
            await fx.PostResultAsync(turnId, callId, new ToolResultPost { Text = "stopped" });
            await stream.ReadToEndAsync();
        }
    }

    [Fact]
    public async Task A_rule_taken_back_asks_again()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Offering());
        await SetRuleAsync(fx, "server_action", true);
        var rules = await SetRuleAsync(fx, "server_action", false);
        var standing = rules.Rules.Single(r => r.Permission == "server_action");
        standing.Allowed.Should().BeFalse();
        standing.ChangedAt.Should().NotBeNull();

        var (stream, turnId, callId) = await CallAsync(fx, hash, Steps.Say("Stopped."));
        await using (stream)
        {
            var (_, decision) = await AskAsync(fx, turnId, callId, Stop());
            decision!.Effect.Should().Be(PermissionActions.Ask);
            await ReplyAsync(fx, turnId, decision.RequestId, PermissionReplies.Once);
            await fx.PostResultAsync(turnId, callId, new ToolResultPost { Text = "stopped" });
            await stream.ReadToEndAsync();
        }
    }

    [Fact]
    public async Task An_approval_is_the_persons_alone()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile());
        var (stream, turnId, callId) = await CallAsync(fx, hash, Steps.Say("Stopped."));
        await using (stream)
        {
            var (_, decision) = await AskAsync(fx, turnId, callId, Stop());
            await ReplyAsync(fx, turnId, decision!.RequestId, PermissionReplies.Always);
            await fx.PostResultAsync(turnId, callId, new ToolResultPost { Text = "stopped" });
            await stream.ReadToEndAsync();
        }

        using var client = fx.Client();
        (await client.GetFromJsonAsync(HarnessRoutes.Permissions("someone-else"), Json.PermissionList))!.Approvals.Should().BeEmpty();
    }

    [Fact]
    public async Task A_rejection_rejects_every_other_ask_the_turn_waits_on()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile());
        fx.Scheduler.Enqueue(
            Steps.Call(("server_action", """{"name":"valheim"}"""), ("server_action", """{"name":"terraria"}""")),
            Steps.Say("unused"));
        await using var stream = await fx.OpenTurnAsync(hash);
        var (first, before) = await stream.UntilAsync(FrameTypes.ToolCalled);
        var (second, _) = await stream.UntilAsync(FrameTypes.ToolCalled);
        var turnId = before.First().Str("turnId")!;
        var (_, one) = await AskAsync(fx, turnId, first.Str("callId")!, Stop());
        var (_, two) = await AskAsync(fx, turnId, second.Str("callId")!, Stop("terraria"));

        await ReplyAsync(fx, turnId, one!.RequestId, PermissionReplies.Reject);

        (await ReplyAsync(fx, turnId, two!.RequestId, PermissionReplies.Once)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        var replies = new List<string>();
        while (replies.Count < 2)
            replies.Add((await stream.UntilAsync(FrameTypes.PermissionReplied)).Found.Str("reply")!);
        replies.Should().Equal(PermissionReplies.Reject, PermissionReplies.Reject);
    }

    [Fact]
    public async Task An_ask_answered_twice_or_never_put_is_refused()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile());
        var (stream, turnId, callId) = await CallAsync(fx, hash, Steps.Say("Stopped."));
        await using var open = stream;
        var (_, decision) = await AskAsync(fx, turnId, callId, Stop());

        (await ReplyAsync(fx, turnId, decision!.RequestId, PermissionReplies.Once)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await ReplyAsync(fx, turnId, decision.RequestId, PermissionReplies.Reject)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ReplyAsync(fx, turnId, "per_none", PermissionReplies.Once)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ReplyAsync(fx, turnId, decision.RequestId, PermissionReplies.Once, subject: "someone-else")).StatusCode
            .Should().Be(HttpStatusCode.NotFound, "another person's turn answers as an unknown one");
        (await ReplyAsync(fx, turnId, decision.RequestId, "maybe")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task An_ask_of_a_call_that_is_not_waiting_is_refused()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile());
        var (stream, turnId, callId) = await CallAsync(fx, hash, Steps.Say("Stopped."));
        await using var open = stream;

        (await AskAsync(fx, turnId, "call_none", Stop())).Status.Should().Be(HttpStatusCode.NotFound);
        await AskAsync(fx, turnId, callId, Stop());
        (await AskAsync(fx, turnId, callId, Stop())).Status.Should().Be(HttpStatusCode.Conflict, "a call asks one thing at a time");
    }

    [Fact]
    public async Task An_ask_still_waiting_when_its_turn_ends_is_told_rejected_to_the_persons_other_surfaces()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile());
        await using var follower = await SseStream.OpenAsync(fx.Client(), new HttpRequestMessage(HttpMethod.Get, HarnessRoutes.PersonEvents("user-1")));
        var (stream, turnId, callId) = await CallAsync(fx, hash);
        await using var open = stream;
        var (_, decision) = await AskAsync(fx, turnId, callId, Stop());

        using var client = fx.Client();
        await client.DeleteAsync(HarnessRoutes.Turn(turnId));

        var replied = (await follower.UntilAsync(FrameTypes.PermissionReplied)).Found;
        replied.Str("requestId").Should().Be(decision!.RequestId);
        replied.Str("reply").Should().Be(PermissionReplies.Reject);
    }

    [Fact]
    public async Task The_list_carries_the_profiles_rules()
    {
        await using var fx = new HarnessFixture();
        await fx.RegisterAsync(Profile(Rule("server_action", "*", PermissionActions.Ask), Rule("start_server", "*", PermissionActions.Allow)));
        using var client = fx.Client();

        var list = (await client.GetFromJsonAsync(HarnessRoutes.Permissions("user-1"), Json.PermissionList))!;

        list.Rules.Select(r => (r.Permission, r.Action)).Should().Equal(("server_action", "ask"), ("start_server", "allow"));
    }

    [Fact]
    public async Task A_profile_with_a_rule_that_has_no_known_action_is_refused()
    {
        await using var fx = new HarnessFixture();

        var registered = await fx.Services.GetRequiredService<LocalHarness>().RegisterProfileAsync(
            "kgsm", Profile(Rule("server_action", "*", "maybe")), CancellationToken.None);

        registered.Refusal!.Error.Should().Be(HarnessErrors.ProfileInvalid);
        registered.Refusal.Problems.Should().Contain(p => p.Contains("permissions[0].action"));
    }
}
