using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Voice;
using TheKrystalShip.Llm.Models;
using TheKrystalShip.Voice;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// The hands-free voice session over its routes: the session's life, and every thing an utterance becomes, each reached
/// through the route and read on the person's event stream and in what the harness did.
/// </summary>
public class VoiceTests
{
    private const string Una = "user-1";
    private static readonly AgentContractsJsonContext Json = AgentContractsJsonContext.Default;

    private static async Task<HttpResponseMessage> OpenAsync(
        HarnessFixture fx, string conversation = "c1", string opener = VoiceOpeners.Button, bool speak = false,
        string? key = HarnessFixture.KgsmKey, string subject = Una)
    {
        using var client = fx.Client(key);
        return await client.PutAsync(
            HarnessRoutes.Voice(subject),
            JsonContent.Create(
                new VoiceOpen { ConversationId = conversation, Opener = opener, Speak = speak },
                Json.VoiceOpen));
    }

    private static async Task<VoiceSession> OpenedAsync(HarnessFixture fx, string conversation = "c1", bool speak = false)
    {
        var response = await OpenAsync(fx, conversation, speak: speak);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync(Json.VoiceSession))!;
    }

    private static async Task<HttpResponseMessage> SayAsync(HarnessFixture fx, string text, string? key = HarnessFixture.KgsmKey)
    {
        using var client = fx.Client(key);
        return await client.PostAsync(
            HarnessRoutes.VoiceUtterances(Una), JsonContent.Create(new VoiceUtterance { Text = text }, Json.VoiceUtterance));
    }

    private static async Task<VoiceOutcome> HearAsync(HarnessFixture fx, string text)
    {
        var response = await SayAsync(fx, text);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync(Json.VoiceOutcome))!;
    }

    private static async Task<HarnessError?> ErrorOf(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync(Json.HarnessError);

    // The turn a spoken request opened, followed to its end.
    private static async Task<List<Frame>> FinishedAsync(HarnessFixture fx, VoiceOutcome outcome)
    {
        await using var follow = await SseStream.OpenAsync(
            fx.Client(), new HttpRequestMessage(HttpMethod.Get, HarnessRoutes.PersonTurnEvents(Una, outcome.TurnId!)));
        return await follow.ReadToEndAsync();
    }

    private static Task<SseStream> FollowAsync(HarnessFixture fx, string subject = Una) =>
        SseStream.OpenAsync(fx.Client(), new HttpRequestMessage(HttpMethod.Get, HarnessRoutes.PersonEvents(subject)));

    // A turn waiting on a call: running, with nothing more to say until the test answers.
    private static async Task<(SseStream Stream, string TurnId, string CallId)> RunningAsync(HarnessFixture fx, string hash, string messageId = "m1")
    {
        fx.Scheduler.Enqueue(Steps.Call(("get_status", """{"name":"terraria"}""")));
        var stream = await fx.OpenTurnAsync(hash, messageId: messageId, prompt: "how is terraria");
        var (called, before) = await stream.UntilAsync(FrameTypes.ToolCalled);
        return (stream, before.First().Str("turnId")!, called.Str("callId")!);
    }

    private static PluginProfile ProfileWithAsk(params VoiceCommand[] commands) =>
        Profiles.Kgsm(Profiles.Tool("server_action", ToolClasses.Write), Profiles.Tool("get_status")) with
        {
            VoiceCommands = commands.Length > 0 ? commands : null,
        };

    // ---- the session --------------------------------------------------------------------------

    [Fact]
    public async Task A_session_opens_is_read_kept_alive_and_closed_and_each_step_is_told_to_the_person_s_surfaces()
    {
        await using var fx = new HarnessFixture();
        await fx.RegisterAsync(Profiles.Kgsm());
        await using var follower = await FollowAsync(fx);

        var response = await OpenAsync(fx, speak: true);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var session = (await response.Content.ReadFromJsonAsync(Json.VoiceSession))!;
        (session.ConversationId, session.Opener, session.Speak, session.SpeechFormat)
            .Should().Be(("c1", VoiceOpeners.Button, true, SpeechFormats.Wav));
        session.OpenedAt.Should().Be(fx.Clock.GetUtcNow());
        session.Commands.Select(c => c.Name).Should().Equal("close", "stop", "repeat", "cancel");
        (await follower.UntilAsync(FrameTypes.VoiceOpened)).Found.Data.GetProperty("session").GetProperty("sessionId").GetString()
            .Should().Be(session.SessionId);

        using var client = fx.Client();
        var read = await client.GetAsync(HarnessRoutes.Voice(Una));
        (await read.Content.ReadFromJsonAsync(Json.VoiceSession))!.SessionId.Should().Be(session.SessionId);
        (await client.PostAsync(HarnessRoutes.VoiceAlive(Una), null)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await client.DeleteAsync(HarnessRoutes.Voice(Una))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var closed = (await follower.UntilAsync(FrameTypes.VoiceClosed)).Found;
        (closed.Str("reason"), closed.Str("sessionId")).Should().Be((VoiceCloseReasons.Button, session.SessionId));

        var gone = await client.GetAsync(HarnessRoutes.Voice(Una));
        gone.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ErrorOf(gone))!.Error.Should().Be(HarnessErrors.VoiceClosed);
        var alive = await client.PostAsync(HarnessRoutes.VoiceAlive(Una), null);
        alive.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ErrorOf(alive))!.Error.Should().Be(HarnessErrors.VoiceClosed);
        // Closing what is not open changes nothing.
        (await client.DeleteAsync(HarnessRoutes.Voice(Una))).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Opening_on_another_conversation_moves_the_session_and_the_one_before_ends_moved()
    {
        await using var fx = new HarnessFixture();
        await using var follower = await FollowAsync(fx);
        var first = await OpenedAsync(fx, "c1");

        var second = await OpenedAsync(fx, "c2");

        var closed = (await follower.UntilAsync(FrameTypes.VoiceClosed)).Found;
        (closed.Str("sessionId"), closed.Str("reason"), closed.Str("conversationId")).Should().Be((first.SessionId, VoiceCloseReasons.Moved, "c1"));
        using var client = fx.Client();
        (await (await client.GetAsync(HarnessRoutes.Voice(Una))).Content.ReadFromJsonAsync(Json.VoiceSession))!
            .Should().BeEquivalentTo(new { second.SessionId, ConversationId = "c2" }, o => o.ExcludingMissingMembers());
    }

    [Fact]
    public async Task A_session_no_call_reached_for_ninety_seconds_ends_gone_and_any_call_keeps_it()
    {
        await using var fx = new HarnessFixture();
        await using var follower = await FollowAsync(fx);
        await OpenedAsync(fx);
        using var client = fx.Client();

        fx.Clock.Advance(TimeSpan.FromSeconds(60));
        (await client.PostAsync(HarnessRoutes.VoiceAlive(Una), null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        fx.Clock.Advance(TimeSpan.FromSeconds(60));
        (await client.GetAsync(HarnessRoutes.Voice(Una))).StatusCode.Should().Be(HttpStatusCode.OK);
        fx.Clock.Advance(TimeSpan.FromSeconds(60));
        (await HearAsync(fx, "")).Became.Should().Be(VoiceBecame.Empty);

        fx.Clock.Advance(TimeSpan.FromSeconds(91));
        (await client.GetAsync(HarnessRoutes.Voice(Una))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await follower.UntilAsync(FrameTypes.VoiceClosed)).Found.Str("reason").Should().Be(VoiceCloseReasons.Gone);
        var late = await SayAsync(fx, "hello");
        late.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ErrorOf(late))!.Error.Should().Be(HarnessErrors.VoiceClosed);
    }

    [Fact]
    public async Task The_sweep_ends_a_session_nobody_reached_without_a_call_asking()
    {
        await using var fx = new HarnessFixture();
        await using var follower = await FollowAsync(fx);
        await OpenedAsync(fx);

        fx.Clock.Advance(TimeSpan.FromSeconds(91));
        fx.Services.GetRequiredService<VoiceDesk>().Sweep();

        (await follower.UntilAsync(FrameTypes.VoiceClosed)).Found.Str("reason").Should().Be(VoiceCloseReasons.Gone);
    }

    [Fact]
    public async Task A_session_belongs_to_one_person_and_one_agent()
    {
        await using var fx = new HarnessFixture();
        await OpenedAsync(fx);

        using var movies = fx.Client(HarnessFixture.MoviesKey);
        (await movies.GetAsync(HarnessRoutes.Voice(Una))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        using var kgsm = fx.Client();
        (await kgsm.GetAsync(HarnessRoutes.Voice("user-2"))).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Another person's session on the same agent closes alone.
        (await OpenAsync(fx, "c9", subject: "user-2")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await kgsm.DeleteAsync(HarnessRoutes.Voice("user-2"))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await kgsm.GetAsync(HarnessRoutes.Voice(Una))).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_person_who_does_not_hold_the_agent_s_product_opens_nothing()
    {
        await using var fx = new HarnessFixture();
        fx.Auth.Holds = _ => [];

        (await OpenAsync(fx)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await SayAsync(fx, "hello")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData("", "button")]
    [InlineData("c1", "")]
    [InlineData("c1", "shout")]
    [InlineData("a/b", "button")]
    public async Task A_session_that_names_no_conversation_or_an_unknown_opener_is_a_bad_request(string conversation, string opener)
    {
        await using var fx = new HarnessFixture();

        var response = await OpenAsync(fx, conversation, opener);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ErrorOf(response))!.Error.Should().Be(HarnessErrors.BadRequest);
    }

    // ---- what an utterance becomes ------------------------------------------------------------

    [Fact]
    public async Task Nothing_said_is_empty_and_what_a_recogniser_writes_for_a_quiet_room_is_too()
    {
        await using var fx = new HarnessFixture();
        await OpenedAsync(fx);

        foreach (var text in new[] { "", "  ", "[BLANK_AUDIO]", "(silence)", "..." })
            (await HearAsync(fx, text)).Should().BeEquivalentTo(
                new { Became = VoiceBecame.Empty, TurnId = (string?)null, Say = (string?)null }, o => o.ExcludingMissingMembers());
        fx.Scheduler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task A_close_phrase_ends_the_session_and_says_so_and_a_longer_sentence_does_not()
    {
        await using var fx = new HarnessFixture();
        await fx.RegisterAsync(Profiles.Kgsm());
        await using var follower = await FollowAsync(fx);
        await OpenedAsync(fx);

        fx.Scheduler.Enqueue(Steps.Say("Four."));
        (await HearAsync(fx, "that's all the players?")).Became.Should().Be(VoiceBecame.Turn);

        var closing = await HearAsync(fx, "Stop listening.");
        closing.Became.Should().Be(VoiceBecame.Close);
        closing.Say.Should().NotBeNullOrEmpty();
        var closed = (await follower.UntilAsync(FrameTypes.VoiceClosed)).Found;
        closed.Str("reason").Should().Be(VoiceCloseReasons.Spoken);
        (await SayAsync(fx, "hello")).StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Stop_cancels_the_conversation_s_running_turn_and_with_none_running_cancels_nothing()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await OpenedAsync(fx);
        (await HearAsync(fx, "stop")).Should().BeEquivalentTo(
            new { Became = VoiceBecame.Stop, TurnId = (string?)null }, o => o.ExcludingMissingMembers());

        var (stream, turnId, _) = await RunningAsync(fx, hash);
        await using var _ = stream;

        var stopped = await HearAsync(fx, "Stop.");

        (stopped.Became, stopped.TurnId).Should().Be((VoiceBecame.Stop, turnId));
        (await stream.ReadToEndAsync()).Last().Str("code").Should().Be("cancelled");
    }

    [Fact]
    public async Task Repeat_names_the_turn_whose_answer_the_client_reads_again()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Say("Terraria is running."));
        await using (var turn = await fx.OpenTurnAsync(hash, prompt: "status"))
            await turn.ReadToEndAsync();
        await OpenedAsync(fx);

        var repeated = await HearAsync(fx, "repeat that");

        repeated.Became.Should().Be(VoiceBecame.Repeat);
        repeated.TurnId.Should().StartWith("t_");
        fx.Scheduler.Requests.Should().HaveCount(1, "a repeat asks the model nothing");
    }

    [Fact]
    public async Task Cancel_withdraws_the_newest_message_the_inbox_holds_and_with_none_is_a_stop()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await OpenedAsync(fx);
        var (stream, turnId, _) = await RunningAsync(fx, hash);
        await using var _ = stream;
        await using (var queued = await fx.OpenTurnAsync(hash, messageId: "m2", prompt: "and factorio"))
            (await queued.ReadToEndAsync()).Should().ContainSingle().Which.Type.Should().Be(FrameTypes.InputHeld);
        var harness = fx.Services.GetRequiredService<LocalHarness>();
        var held = harness.InboxOf("kgsm", Una, "c1").Inputs.Should().ContainSingle().Subject;

        var withdrawn = await HearAsync(fx, "cancel");

        (withdrawn.Became, withdrawn.InputId).Should().Be((VoiceBecame.Cancel, held.InputId));
        harness.InboxOf("kgsm", Una, "c1").Inputs.Should().BeEmpty();

        var stopped = await HearAsync(fx, "cancel");
        (stopped.Became, stopped.TurnId, stopped.InputId).Should().Be((VoiceBecame.Cancel, turnId, null));
    }

    [Fact]
    public async Task A_command_of_the_agent_is_handed_to_the_page_with_its_arguments_and_no_turn_starts()
    {
        await using var fx = new HarnessFixture();
        await fx.RegisterAsync(ProfileWithAsk(
            new VoiceCommand { Name = "next", Phrases = ["next", "next step", "siguiente"] },
            new VoiceCommand { Name = "timer", Phrases = ["set a timer for {minutes:number} minutes", "timer {minutes:number} minutes"] }));
        var session = await OpenedAsync(fx);
        session.Commands.Select(c => c.Name).Should().Equal("close", "stop", "repeat", "cancel", "next", "timer");

        var next = await HearAsync(fx, "Next step.");
        (next.Became, next.Command!.Name).Should().Be((VoiceBecame.Command, "next"));
        next.TurnId.Should().BeNull();

        var timer = await HearAsync(fx, "Set a timer for twenty five minutes");
        (timer.Command!.Name, timer.Command.Args["minutes"].Number).Should().Be(("timer", 25d));
        (await HearAsync(fx, "timer 5 minutes")).Command!.Args["minutes"].Number.Should().Be(5d);

        // A command inside a sentence is a request like any other.
        fx.Scheduler.Enqueue(Steps.Say("Ok."));
        var request = await HearAsync(fx, "can you go to the next step please");
        request.Became.Should().Be(VoiceBecame.Turn);
        await FinishedAsync(fx, request);
        fx.Scheduler.Requests.Should().HaveCount(1);
    }

    [Fact]
    public async Task A_command_arrives_on_the_wire_with_numbers_as_numbers_and_texts_as_strings()
    {
        await using var fx = new HarnessFixture();
        await fx.RegisterAsync(ProfileWithAsk(new VoiceCommand { Name = "note", Phrases = ["note {minutes:number} minutes {what:text}"] }));
        await OpenedAsync(fx);

        var response = await SayAsync(fx, "note 5 minutes the oven");

        var args = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("command").GetProperty("args");
        (args.GetProperty("minutes").GetInt32(), args.GetProperty("what").GetString()).Should().Be((5, "the oven"));
    }

    [Fact]
    public async Task A_clear_yes_or_no_answers_the_ask_that_waits_as_a_spoken_answer_and_stop_is_a_no()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(ProfileWithAsk());
        await OpenedAsync(fx);
        await using var follower = await FollowAsync(fx);

        fx.Scheduler.Enqueue(Steps.Call(("server_action", """{"name":"valheim"}""")), Steps.Say("Valheim is stopped."));
        await using var first = await fx.OpenTurnAsync(hash, prompt: "stop valheim");
        var (called, before) = await first.UntilAsync(FrameTypes.ToolCalled);
        var turnId = before.First().Str("turnId")!;
        var decision = (await (await fx.AskAsync(turnId, called.Str("callId")!, new PermissionAskPost
        {
            Patterns = ["valheim"], Title = "Stop valheim", Summary = "Stop the valheim server.",
        })).Content.ReadFromJsonAsync(Json.PermissionDecision))!;

        var yes = await HearAsync(fx, "Yeah, go ahead.");

        (yes.Became, yes.RequestId, yes.TurnId).Should().Be((VoiceBecame.Answer, decision.RequestId, turnId));
        var replied = (await first.UntilAsync(FrameTypes.PermissionReplied)).Found;
        (replied.Str("reply"), replied.Str("source")).Should().Be((PermissionReplies.Once, AnswerSources.Voice));
        await fx.PostResultAsync(turnId, called.Str("callId")!, new ToolResultPost { Text = "stopped" });
        await first.ReadToEndAsync();

        // The same words spoken to an ask that waits no longer are a request.
        fx.Scheduler.Enqueue(Steps.Say("Sure."));
        await FinishedAsync(fx, await HearAsync(fx, "yes"));

        // The next ask: stop is the person's no, not a cancelled turn.
        fx.Scheduler.Enqueue(Steps.Call(("server_action", """{"name":"valheim"}""")), Steps.Say("Left alone."));
        await using var second = await fx.OpenTurnAsync(hash, messageId: "m2", prompt: "stop valheim again");
        var (calledAgain, beforeAgain) = await second.UntilAsync(FrameTypes.ToolCalled);
        var secondTurn = beforeAgain.First().Str("turnId")!;
        var secondDecision = (await (await fx.AskAsync(secondTurn, calledAgain.Str("callId")!, new PermissionAskPost
        {
            Patterns = ["valheim"], Title = "Stop valheim",
        })).Content.ReadFromJsonAsync(Json.PermissionDecision))!;

        var no = await HearAsync(fx, "stop");

        (no.Became, no.RequestId).Should().Be((VoiceBecame.Answer, secondDecision.RequestId));
        (await second.UntilAsync(FrameTypes.PermissionReplied)).Found.Str("reply").Should().Be(PermissionReplies.Reject);
        fx.Services.GetRequiredService<LocalHarness>().Find("kgsm", secondTurn)!.CancelRequested.Should().BeFalse();
        _ = follower;
    }

    [Fact]
    public async Task Words_that_are_neither_a_yes_nor_a_no_leave_the_ask_waiting_and_ask_again_twice_then_say_nothing()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(ProfileWithAsk());
        await OpenedAsync(fx);
        fx.Scheduler.Enqueue(Steps.Call(("server_action", """{"name":"valheim"}""")), Steps.Say("Done."));
        await using var turn = await fx.OpenTurnAsync(hash, prompt: "stop valheim");
        var (called, before) = await turn.UntilAsync(FrameTypes.ToolCalled);
        var decision = (await (await fx.AskAsync(before.First().Str("turnId")!, called.Str("callId")!, new PermissionAskPost
        {
            Patterns = ["valheim"], Title = "Stop valheim",
        })).Content.ReadFromJsonAsync(Json.PermissionDecision))!;

        var heard = new List<VoiceOutcome>();
        foreach (var text in new[] { "banana", "maybe", "hmm what was the question" })
            heard.Add(await HearAsync(fx, text));

        heard.Select(h => h.Became).Should().OnlyContain(b => b == VoiceBecame.Unclear);
        heard.Select(h => h.RequestId).Should().OnlyContain(r => r == decision.RequestId);
        heard[0].Say.Should().Contain("Stop valheim");
        heard[1].Say.Should().NotBeNull();
        heard[2].Say.Should().BeNull();
        // The ask still waits: a clear yes answers it.
        (await HearAsync(fx, "yes")).Became.Should().Be(VoiceBecame.Answer);
    }

    [Fact]
    public async Task What_is_said_after_a_question_the_last_turn_ended_with_is_its_free_text_answer()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Call(("question", """{"questions":[{"question":"Which genre?","header":"Genre","options":[{"label":"Thriller"},{"label":"Comedy"}]}]}""")));
        await using (var asked = await fx.OpenTurnAsync(hash, prompt: "a film"))
            await asked.ReadToEndAsync();
        await OpenedAsync(fx);
        fx.Scheduler.Enqueue(Steps.Say("A comedy it is."));

        var answered = await HearAsync(fx, "something funny");

        answered.Became.Should().Be(VoiceBecame.Question);
        answered.TurnId.Should().NotBeNullOrEmpty();
        answered.Say.Should().BeNull();
        await using var follow = await SseStream.OpenAsync(
            fx.Client(), new HttpRequestMessage(HttpMethod.Get, HarnessRoutes.PersonTurnEvents(Una, answered.TurnId!)));
        (await follow.ReadToEndAsync()).Last().Str("text").Should().Be("A comedy it is.");
        fx.Scheduler.Requests.Last().Messages.Select(m => m.Content).Should().Contain(c => c != null && c.Contains("Answers: Genre: something funny"));

        // Once answered, the next words are a request again.
        fx.Scheduler.Enqueue(Steps.Say("Sure."));
        (await HearAsync(fx, "thanks")).Became.Should().Be(VoiceBecame.Turn);
    }

    // ---- speech heard with no words -----------------------------------------------------------

    private static async Task<VoiceOutcome> UnheardAsync(HarnessFixture fx)
    {
        using var client = fx.Client();
        var response = await SayWith(client, new VoiceUtterance { Unheard = true });
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync(Json.VoiceOutcome))!;
    }

    [Fact]
    public async Task Unheard_speech_with_no_answer_awaited_is_empty_and_opens_nothing()
    {
        await using var fx = new HarnessFixture();
        await fx.RegisterAsync(Profiles.Kgsm());
        await OpenedAsync(fx);

        var unheard = await UnheardAsync(fx);

        unheard.Should().BeEquivalentTo(
            new { Became = VoiceBecame.Empty, Heard = "", TurnId = (string?)null, Say = (string?)null, Provisional = false },
            o => o.ExcludingMissingMembers());
        fx.Scheduler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Unheard_speech_while_an_ask_waits_asks_again_and_counts_with_unclear_words_toward_the_limit()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(ProfileWithAsk());
        await OpenedAsync(fx);
        fx.Scheduler.Enqueue(Steps.Call(("server_action", """{"name":"valheim"}""")), Steps.Say("Done."));
        await using var turn = await fx.OpenTurnAsync(hash, prompt: "stop valheim");
        var (called, before) = await turn.UntilAsync(FrameTypes.ToolCalled);
        var turnId = before.First().Str("turnId")!;
        var decision = (await (await fx.AskAsync(turnId, called.Str("callId")!, new PermissionAskPost
        {
            Patterns = ["valheim"], Title = "Stop valheim",
        })).Content.ReadFromJsonAsync(Json.PermissionDecision))!;

        var first = await UnheardAsync(fx);
        var words = await HearAsync(fx, "banana");
        var third = await UnheardAsync(fx);

        (first.Became, first.RequestId, first.TurnId).Should().Be((VoiceBecame.Unclear, decision.RequestId, turnId));
        first.Say.Should().Be("Sorry, I didn't catch that. Stop valheim? Say yes or no.");
        words.Say.Should().NotBeNull("the unclear words are the second time the ask is put");
        (third.Became, third.Say).Should().Be((VoiceBecame.Unclear, null), "past the limit the ask is left to the buttons");
        (await HearAsync(fx, "no")).Became.Should().Be(VoiceBecame.Answer, "the ask still waits");
    }

    [Fact]
    public async Task Unheard_speech_after_a_question_the_last_turn_ended_with_asks_again_twice_and_the_words_then_answer_it()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Call(("question", """{"questions":[{"question":"Which genre?","header":"Genre","options":[{"label":"Thriller"},{"label":"Comedy"}]}]}""")));
        await using (var asked = await fx.OpenTurnAsync(hash, prompt: "a film"))
            await asked.ReadToEndAsync();
        await OpenedAsync(fx);
        var requests = fx.Scheduler.Requests.Count;

        var heard = new List<VoiceOutcome>();
        for (var i = 0; i < 3; i++)
            heard.Add(await UnheardAsync(fx));

        heard.Should().OnlyContain(h => h.Became == VoiceBecame.Unclear && h.TurnId == null && h.RequestId == null);
        heard.Select(h => h.Say).Should().Equal(
            "Sorry, I didn't catch that. Could you say it again?", "Sorry, I didn't catch that. Could you say it again?", null);
        fx.Scheduler.Requests.Should().HaveCount(requests, "asking again involves no model");

        fx.Scheduler.Enqueue(Steps.Say("A comedy it is."));
        var answered = await HearAsync(fx, "something funny");
        answered.Became.Should().Be(VoiceBecame.Question, "the question still awaits its answer");
        await FinishedAsync(fx, answered);

        // A new question is asked again afresh.
        fx.Scheduler.Enqueue(Steps.Call(("question", """{"questions":[{"question":"Which year?","header":"Year","options":[{"label":"Old"},{"label":"New"}]}]}""")));
        await FinishedAsync(fx, await HearAsync(fx, "a film again"));
        (await UnheardAsync(fx)).Say.Should().NotBeNull();
    }

    [Fact]
    public async Task Unheard_speech_while_a_turn_runs_is_empty_and_steers_nothing_into_it()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await OpenedAsync(fx);
        var (stream, _, _) = await RunningAsync(fx, hash);
        await using var __ = stream;

        (await UnheardAsync(fx)).Became.Should().Be(VoiceBecame.Empty);
        fx.Services.GetRequiredService<LocalHarness>().InboxOf("kgsm", Una, "c1").Inputs.Should().BeEmpty();
    }

    [Theory]
    [InlineData("", null, null, null)]
    [InlineData("no", null, null, null)]
    [InlineData(null, 0.9, 900, null)]
    [InlineData(null, null, 900, null)]
    [InlineData(null, null, null, "ut_any")]
    public async Task Unheard_speech_with_text_a_verdict_or_a_continuation_is_a_bad_request(string? text, double? endOfTurn, int? audioMs, string? continues)
    {
        await using var fx = new HarnessFixture();
        await OpenedAsync(fx);
        using var client = fx.Client();

        var response = await SayWith(
            client, new VoiceUtterance { Unheard = true, Text = text, EndOfTurn = endOfTurn, AudioMs = audioMs, Continues = continues });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var refused = (await ErrorOf(response))!;
        refused.Error.Should().Be(HarnessErrors.BadRequest);
        refused.Problems.Should().ContainSingle().Which.Should().Contain("unheard");
        fx.Scheduler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Speech_while_a_turn_runs_is_held_as_a_steer_and_delivered_into_it()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await OpenedAsync(fx);
        var (stream, turnId, callId) = await RunningAsync(fx, hash);
        await using var _ = stream;

        var steered = await HearAsync(fx, "and factorio too");

        (steered.Became, steered.TurnId, steered.Say).Should().Be((VoiceBecame.Steer, turnId, null));
        steered.InputId.Should().NotBeNullOrEmpty();
        var held = fx.Services.GetRequiredService<LocalHarness>().InboxOf("kgsm", Una, "c1").Inputs.Should().ContainSingle().Subject;
        (held.InputId, held.Delivery).Should().Be((steered.InputId!, InputDeliveries.Steer));

        fx.Scheduler.Enqueue(Steps.Say("Both are running."));
        await fx.PostResultAsync(turnId, callId, new ToolResultPost { Text = "running" });
        (await stream.ReadToEndAsync()).Should().Contain(f => f.Type == FrameTypes.InputDelivered && f.Str("text") == "and factorio too");
    }

    [Fact]
    public async Task Other_speech_opens_a_turn_in_the_session_s_voice_and_says_nothing()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await using var follower = await FollowAsync(fx);
        await OpenedAsync(fx);
        fx.Scheduler.Enqueue(Steps.Say("Terraria is running."));

        var quiet = await HearAsync(fx, "how is terraria");

        (quiet.Became, quiet.Say).Should().Be((VoiceBecame.Turn, null));
        await using (var follow = await SseStream.OpenAsync(
            fx.Client(), new HttpRequestMessage(HttpMethod.Get, HarnessRoutes.PersonTurnEvents(Una, quiet.TurnId!))))
            (await follow.ReadToEndAsync()).Last().Str("text").Should().Be("Terraria is running.");
        fx.Services.GetRequiredService<LocalHarness>().Find("kgsm", quiet.TurnId!)!.Request.Should().BeEquivalentTo(new
        {
            Prompt = "how is terraria", ConversationId = "c1", Speak = false, SpeechFormat = SpeechFormats.Wav,
            Switches = new { VoiceStyle = true },
        }, o => o.ExcludingMissingMembers());
        // The turn is on the person's event stream as every turn is.
        (await follower.UntilAsync(FrameTypes.TurnStarted)).Found.Str("turnId").Should().Be(quiet.TurnId);

        await OpenedAsync(fx, speak: true);
        fx.Scheduler.Enqueue(Steps.Say("Valheim too."));
        var spoken = await HearAsync(fx, "and valheim");
        spoken.Became.Should().Be(VoiceBecame.Turn);
        spoken.Say.Should().BeNull();
        fx.Services.GetRequiredService<LocalHarness>().Find("kgsm", spoken.TurnId!)!.Request.Speak.Should().BeTrue();
    }

    [Fact]
    public async Task Every_utterance_is_told_to_the_person_s_surfaces_without_the_line_for_the_one_that_spoke()
    {
        await using var fx = new HarnessFixture();
        await fx.RegisterAsync(Profiles.Kgsm());
        await OpenedAsync(fx);
        await using var follower = await FollowAsync(fx);

        var outcome = await HearAsync(fx, "Stop listening.");

        var heard = (await follower.UntilAsync(FrameTypes.VoiceHeard)).Found;
        heard.Data.GetProperty("outcome").GetProperty("utteranceId").GetString().Should().Be(outcome.UtteranceId);
        heard.Data.GetProperty("outcome").GetProperty("became").GetString().Should().Be(VoiceBecame.Close);
        heard.Data.GetProperty("outcome").GetProperty("heard").GetString().Should().Be("Stop listening.");
        heard.Data.GetProperty("outcome").TryGetProperty("say", out _).Should().BeFalse();
        outcome.Say.Should().NotBeNullOrEmpty();
    }

    // ---- the body of an utterance -------------------------------------------------------------

    [Fact]
    public async Task An_utterance_that_is_neither_a_recording_nor_text_or_continues_nothing_known_is_a_bad_request()
    {
        await using var fx = new HarnessFixture();
        await OpenedAsync(fx);
        using var client = fx.Client();
        var route = HarnessRoutes.VoiceUtterances(Una);

        var noText = await client.PostAsync(route, JsonContent.Create(new VoiceUtterance(), Json.VoiceUtterance));
        var plain = await client.PostAsync(route, new StringContent("hello", System.Text.Encoding.UTF8, "text/plain"));
        var unknown = await SayWith(client, new VoiceUtterance { Text = "more", Continues = "ut_nope" });

        foreach (var response in new[] { noText, plain, unknown })
        {
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await ErrorOf(response))!.Error.Should().Be(HarnessErrors.BadRequest);
        }

        // A continuation of an utterance the session heard is accepted.
        var heard = await HearAsync(fx, "");
        (await SayWith(client, new VoiceUtterance { Text = "", Continues = heard.UtteranceId }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private static Task<HttpResponseMessage> SayWith(HttpClient client, VoiceUtterance body) =>
        client.PostAsync(HarnessRoutes.VoiceUtterances(Una), JsonContent.Create(body, Json.VoiceUtterance));

    private static ByteArrayContent Pcm(byte[] audio, string type = "audio/L16; rate=16000")
    {
        var content = new ByteArrayContent(audio);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse(type);
        return content;
    }

    [Fact]
    public async Task A_recording_is_transcribed_by_the_speech_path_with_the_vocabulary_and_read_as_text_is()
    {
        var speech = new FakeSpeechBackend { Hearing = (SpeechProtocol.Outcome.Done, "Stop listening.") };
        await using var fx = new HarnessFixture(speech: speech);
        await OpenedAsync(fx);
        using var client = fx.Client();
        using var request = new HttpRequestMessage(HttpMethod.Post, HarnessRoutes.VoiceUtterances(Una)) { Content = Pcm(new byte[3200]) };
        request.Headers.TryAddWithoutValidation(HarnessRoutes.SpeechVocabularyHeader, SpeechVocabularyHeader.Encode(["Terraria"]));

        var response = await client.SendAsync(request);

        var outcome = (await response.Content.ReadFromJsonAsync(Json.VoiceOutcome))!;
        (outcome.Heard, outcome.Became).Should().Be(("Stop listening.", VoiceBecame.Close));
        var heard = speech.Heard.Should().ContainSingle().Subject;
        heard.Pcm.Should().HaveCount(3200);
        heard.Priming.Should().Contain("Terraria");
    }

    [Fact]
    public async Task A_recording_where_no_daemon_hears_is_speech_unavailable_and_a_text_still_works()
    {
        await using var fx = new HarnessFixture();
        await OpenedAsync(fx);
        using var client = fx.Client();

        var response = await client.PostAsync(HarnessRoutes.VoiceUtterances(Una), Pcm(new byte[3200]));

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await ErrorOf(response))!.Error.Should().Be(HarnessErrors.SpeechUnavailable);
        (await HearAsync(fx, "")).Became.Should().Be(VoiceBecame.Empty);
    }

    [Fact]
    public async Task A_recording_of_the_wrong_rate_or_width_or_a_daemon_that_failed_is_refused_for_what_it_is()
    {
        var speech = new FakeSpeechBackend { Hearing = (SpeechProtocol.Outcome.Failed, "") };
        await using var fx = new HarnessFixture(speech: speech);
        await OpenedAsync(fx);
        using var client = fx.Client();
        var route = HarnessRoutes.VoiceUtterances(Una);

        (await client.PostAsync(route, Pcm(new byte[3200], "audio/L16; rate=44100"))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PostAsync(route, Pcm(new byte[3201]))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PostAsync(route, Pcm([]))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PostAsync(route, Pcm(new byte[3200]))).StatusCode.Should().Be(HttpStatusCode.BadGateway);
    }

    [Fact]
    public async Task A_recording_for_a_session_that_is_not_open_is_refused_before_it_is_transcribed()
    {
        var speech = new FakeSpeechBackend();
        await using var fx = new HarnessFixture(speech: speech);
        using var client = fx.Client();

        var response = await client.PostAsync(HarnessRoutes.VoiceUtterances(Una), Pcm(new byte[3200]));

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        speech.Heard.Should().BeEmpty();
    }

    // ---- the agent's commands and the prompt hash ---------------------------------------------

    [Fact]
    public async Task Voice_commands_are_no_part_of_the_prompt_hash_and_a_change_to_them_reaches_the_next_session()
    {
        await using var fx = new HarnessFixture();
        var plain = await fx.RegisterAsync(ProfileWithAsk());
        var withCommands = await fx.RegisterAsync(ProfileWithAsk(new VoiceCommand { Name = "next", Phrases = ["next"] }));
        var changed = await fx.RegisterAsync(ProfileWithAsk(new VoiceCommand { Name = "back", Phrases = ["back", "go back"] }));

        (withCommands, changed).Should().Be((plain, plain));
        ProfileWithAsk().ContentHash().Should().Be(ProfileWithAsk(new VoiceCommand { Name = "x", Phrases = ["x"] }).ContentHash());
        var session = await OpenedAsync(fx);
        session.Commands.Select(c => c.Name).Should().Equal("close", "stop", "repeat", "cancel", "back");
    }

    private sealed class Captured : ILoggerProvider
    {
        public List<string> Warnings { get; } = [];

        public ILogger CreateLogger(string categoryName) => new Sink(this);

        public void Dispose()
        {
        }

        private sealed class Sink(Captured owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (logLevel == LogLevel.Warning)
                    lock (owner.Warnings)
                        owner.Warnings.Add(formatter(state, exception));
            }
        }
    }

    [Fact]
    public async Task A_voice_command_that_cannot_be_matched_is_left_out_with_a_warning_and_the_rest_and_the_profile_stand()
    {
        var logs = new Captured();
        await using var fx = new HarnessFixture(configure: b => b.Logging.AddProvider(logs));

        await fx.RegisterAsync(ProfileWithAsk(
            new VoiceCommand { Name = "stop", Phrases = ["halt"] },
            new VoiceCommand { Name = "Next", Phrases = ["next"] },
            new VoiceCommand { Name = "empty", Phrases = [] },
            new VoiceCommand { Name = "bare", Phrases = ["{x:number}"] },
            new VoiceCommand { Name = "sides", Phrases = ["go {x:number}{y:number}"] },
            new VoiceCommand { Name = "kind", Phrases = ["go {x:colour}"] },
            new VoiceCommand { Name = "good", Phrases = ["fine", "go on"] }));

        (await OpenedAsync(fx)).Commands.Select(c => c.Name).Should().Equal("close", "stop", "repeat", "cancel", "good");
        (await HearAsync(fx, "go on")).Command!.Name.Should().Be("good");
        var warnings = logs.Warnings.Where(w => w.Contains("voice command")).ToList();
        warnings.Should().HaveCount(6);
        warnings.Should().OnlyContain(w => w.Contains("kgsm"));
        warnings.Should().Contain(w => w.Contains("'stop'") && w.Contains("harness's own"));
    }

    [Fact]
    public async Task The_front_set_fields_of_a_session_are_applied_to_every_turn_it_opens()
    {
        await using var fx = new HarnessFixture();
        await fx.RegisterAsync(Profiles.Kgsm());
        using var client = fx.Client();
        (await client.PutAsync(
            HarnessRoutes.Voice(Una),
            JsonContent.Create(
                new VoiceOpen { ConversationId = "c1", Opener = VoiceOpeners.Button, MayDraw = true, MayManageKnowledge = true, DisplayName = "Una" },
                Json.VoiceOpen))).StatusCode.Should().Be(HttpStatusCode.OK);
        fx.Scheduler.Enqueue(Steps.Say("Hi."));

        var turn = await HearAsync(fx, "hello");

        fx.Services.GetRequiredService<LocalHarness>().Find("kgsm", turn.TurnId!)!.Request.Should().BeEquivalentTo(
            new { MayDraw = true, MayManageKnowledge = true, Person = new { Subject = Una, DisplayName = "Una" } },
            o => o.ExcludingMissingMembers());
        await FinishedAsync(fx, turn);
    }

    [Fact]
    public async Task A_session_opened_without_the_front_set_fields_opens_turns_that_may_not_draw_or_manage()
    {
        await using var fx = new HarnessFixture();
        await fx.RegisterAsync(Profiles.Kgsm());
        await OpenedAsync(fx);
        fx.Scheduler.Enqueue(Steps.Say("Hi."));

        var turn = await HearAsync(fx, "hello");

        fx.Services.GetRequiredService<LocalHarness>().Find("kgsm", turn.TurnId!)!.Request.Should().BeEquivalentTo(
            new { MayDraw = false, MayManageKnowledge = false }, o => o.ExcludingMissingMembers());
        await FinishedAsync(fx, turn);
    }
}
