using System.Net;
using System.Net.Http.Json;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Llm.Agent;
using TheKrystalShip.Llm.Models;
using TheKrystalShip.Testing;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// A conversation's inbox, the one way into it: a message sent while a turn runs is held there, queued for a turn of its
/// own by default or steered into the running turn before its next model call, and listed, changed and cancelled until
/// then.
/// </summary>
public class InboxTests
{
    private const string Una = "user-1";
    private const string Call = """{"name":"terraria-1"}""";

    /// <summary>Opens a turn that calls a tool and waits on it; answers the turn's id and the call's.</summary>
    private static async Task<(Turn Stream, string TurnId, string CallId)> WaitingOnACallAsync(HarnessFixture fx, string hash)
    {
        fx.Scheduler.Enqueue(Steps.Call(("get_status", Call)));
        var stream = await fx.OpenTurnAsync(hash, messageId: "m1", prompt: "how is terraria");
        var called = await stream.CalledAsync();
        return (stream, stream.Id, called.CallId);
    }

    /// <summary>Sends a message that the conversation's inbox holds; answers what holds it, and the turn it waits behind.</summary>
    private static async Task<(PendingInput Input, string TurnId)> SendAsync(HarnessFixture fx, string hash, string messageId, string prompt, string? delivery = null)
    {
        await using var turn = await fx.OpenTurnAsync(hash, messageId: messageId, prompt: prompt, terms: new AcpTerms { Delivery = delivery });
        turn.Held.Should().BeTrue();
        return ((await InboxAsync(fx)).Inputs.Single(i => i.MessageId == messageId), turn.Id);
    }

    private static async Task<ConversationInbox> InboxAsync(HarnessFixture fx)
    {
        using var client = fx.Client();
        return (await client.GetFromJsonAsync(HarnessRoutes.Inbox(Una, "c1"), AgentContractsJsonContext.Default.ConversationInbox))!;
    }

    private static async Task<PluginWork> WorkAsync(HarnessFixture fx)
    {
        return await fx.Services.GetRequiredService<LocalHarness>().WorkAsync("kgsm");
    }

    private static async Task<ConversationHistory> HistoryAsync(HarnessFixture fx)
    {
        using var client = fx.Client();
        return (await client.GetFromJsonAsync(HarnessRoutes.Conversation(Una, "c1"), AgentContractsJsonContext.Default.ConversationHistory))!;
    }

    [Fact]
    public async Task A_message_sent_while_a_turn_runs_is_steered_into_it_before_its_next_model_call()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var (running, turnId, callId) = await WaitingOnACallAsync(fx, hash);
        await using var _ = running;

        var held = await SendAsync(fx, hash, "m2", "and factorio too", InputDeliveries.Steer);
        (held.Input.Delivery, held.TurnId).Should().Be((InputDeliveries.Steer, turnId));

        fx.Scheduler.Enqueue(Steps.Say("Both are running."));
        await fx.PostResultAsync(turnId, callId, new ToolResultPost { Text = "running" });
        var frames = await running.EndedAsync();

        frames.Steered.Select(s => s.Text).Should().Equal("and factorio too");
        frames.Reply.Should().Be("Both are running.");
        var sent = fx.Scheduler.Requests.Last().Messages;
        sent[^2].Role.Should().Be(LlmRole.Tool);
        sent[^1].Content.Should().Be(SteerMarker.Wrap("and factorio too"));

        var turn = (await HistoryAsync(fx)).Entries.Should().ContainSingle().Subject.Turn!;
        var steer = turn.Steers.Should().ContainSingle().Subject;
        (steer.Text, steer.MessageId, steer.After).Should().Be(("and factorio too", "m2", 1));
        (await InboxAsync(fx)).Inputs.Should().BeEmpty();

        // Sent again, the message is answered with the turn that took it.
        await using (var again = await fx.OpenTurnAsync(hash, messageId: "m2", prompt: "and factorio too"))
            again.Id.Should().Be(turnId);

        // A later turn reads the steer where it stood, in its marker.
        fx.Scheduler.Enqueue(Steps.Say("You are welcome."));
        await using (var next = await fx.OpenTurnAsync(hash, messageId: "m3", prompt: "thanks"))
            await next.EndedAsync();
        var replayed = fx.Scheduler.Requests.Last().Messages;
        var steered = replayed.ToList().FindIndex(m => m.Content == SteerMarker.Wrap("and factorio too"));
        steered.Should().BePositive();
        (replayed[steered - 1].Role, replayed[steered + 1].Content).Should().Be((LlmRole.Tool, "Both are running."));
    }

    [Fact]
    public async Task A_steer_sent_while_the_reply_is_written_goes_on_in_the_same_turn()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fx.Scheduler.Enqueue(Steps.SayAfter(gate.Task, "Hello there."), Steps.Say("And hello again."));
        await using var running = await fx.OpenTurnAsync(hash, messageId: "m1", prompt: "hello");
        await fx.Scheduler.WaitForRequestsAsync(1);

        (await SendAsync(fx, hash, "m2", "are you there?", InputDeliveries.Steer)).Input.Delivery.Should().Be(InputDeliveries.Steer);
        gate.SetResult();

        (await running.EndedAsync()).Reply.Should().Be("Hello there.\n\nAnd hello again.");
        var sent = fx.Scheduler.Requests.Last().Messages;
        (sent[^2].Role, sent[^2].Content).Should().Be((LlmRole.Assistant, "Hello there."));
        sent[^1].Content.Should().Be(SteerMarker.Wrap("are you there?") + "\n\n" + new LlmAgentOptions().LateSteerNote);

        // The record says how much of the reply stood before the steer, so a surface draws it between the two parts.
        var turn = (await HistoryAsync(fx)).Entries.Should().ContainSingle().Subject.Turn!;
        turn.Steers.Should().ContainSingle().Which.ReplyAt.Should().Be("Hello there.".Length);

        // A later turn reads the reply's first part, the steer, then the rest.
        fx.Scheduler.Enqueue(Steps.Say("Still here."));
        await using (var next = await fx.OpenTurnAsync(hash, messageId: "m3", prompt: "ok"))
            await next.EndedAsync();
        var replayed = fx.Scheduler.Requests.Last().Messages.ToList();
        var steered = replayed.FindIndex(m => m.Content == SteerMarker.Wrap("are you there?"));
        (replayed[steered - 1].Content, replayed[steered + 1].Content).Should().Be(("Hello there.", "And hello again."));
    }

    [Fact]
    public async Task A_steer_taken_before_the_reply_has_no_place_in_it()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var (running, turnId, callId) = await WaitingOnACallAsync(fx, hash);
        await using var _ = running;
        await SendAsync(fx, hash, "m2", "and factorio too", InputDeliveries.Steer);

        fx.Scheduler.Enqueue(Steps.Say("Both are running."));
        await fx.PostResultAsync(turnId, callId, new ToolResultPost { Text = "running" });
        await running.EndedAsync();

        (await HistoryAsync(fx)).Entries.Single().Turn!.Steers.Single().ReplyAt.Should().BeNull();
    }

    [Fact]
    public async Task A_message_sent_while_a_turn_runs_waits_for_it_to_end_by_default_and_its_own_turn_is_started_by_its_id()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var (running, turnId, callId) = await WaitingOnACallAsync(fx, hash);
        await using var _ = running;

        var held = await SendAsync(fx, hash, "m2", "then restart factorio");
        held.Input.Delivery.Should().Be(InputDeliveries.Queue);
        var inputId = held.Input.InputId;
        (await InboxAsync(fx)).Inputs.Should().ContainSingle().Which.Delivery.Should().Be(InputDeliveries.Queue);
        (await WorkAsync(fx)).Queued.Should().BeEmpty("the running turn still takes input");

        fx.Scheduler.Enqueue(Steps.Say("Terraria is running."));
        await fx.PostResultAsync(turnId, callId, new ToolResultPost { Text = "running" });
        await running.EndedAsync();

        var due = (await WorkAsync(fx)).Queued.Should().ContainSingle().Subject;
        (due.InputId, due.MessageId, due.Subject).Should().Be((inputId, "m2", Una));

        fx.Scheduler.Enqueue(Steps.Say("Noted."));
        await using (var own = await fx.StartWorkAsync(due))
            (await own.EndedAsync()).Reply.Should().Be("Noted.");

        fx.Scheduler.Requests.Last().Messages.Last(m => m.Role == LlmRole.User).Content.Should().StartWith("then restart factorio");
        (await HistoryAsync(fx)).Entries.Select(e => e.Turn!.Prompt).Should().Equal("how is terraria", "then restart factorio");
        (await InboxAsync(fx)).Inputs.Should().BeEmpty();
        (await WorkAsync(fx)).Queued.Should().BeEmpty();

        var gone = await HarnessFixture.RefusedAsync(() => fx.StartTurnAsync(hash, r => r.InputId = inputId, messageId: "m9", prompt: ""));
        gone.Status.Should().Be(409);
    }

    [Fact]
    public async Task A_held_message_is_switched_between_steer_and_queue_and_cancelled_until_it_is_delivered()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await using var events = await fx.FollowAsync(Una);
        var (running, turnId, callId) = await WaitingOnACallAsync(fx, hash);
        await using var _ = running;
        var inputId = (await SendAsync(fx, hash, "m2", "never mind that")).Input.InputId;

        using var client = fx.Client();
        (await client.PatchAsync(
                HarnessRoutes.InboxInput(Una, "c1", inputId),
                JsonContent.Create(new InboxDeliveryPatch { Delivery = InputDeliveries.Steer }, AgentContractsJsonContext.Default.InboxDeliveryPatch)))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await InboxAsync(fx)).Inputs.Single().Delivery.Should().Be(InputDeliveries.Steer);

        (await client.DeleteAsync(HarnessRoutes.InboxInput(Una, "c1", inputId))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await InboxAsync(fx)).Inputs.Should().BeEmpty();
        (await client.DeleteAsync(HarnessRoutes.InboxInput(Una, "c1", inputId))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.PatchAsync(
                HarnessRoutes.InboxInput(Una, "c1", inputId),
                JsonContent.Create(new InboxDeliveryPatch { Delivery = InputDeliveries.Steer }, AgentContractsJsonContext.Default.InboxDeliveryPatch)))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);

        await Eventually.Holds(() => events.Surface.HappenedSoFar.OfType<InboxUpdatedEvent>().Count() >= 3, "each change is told");
        events.Surface.HappenedSoFar.OfType<InboxUpdatedEvent>().Select(u => u.Inputs.Count).Should().Equal(1, 1, 0);

        fx.Scheduler.Enqueue(Steps.Say("Terraria is running."));
        await fx.PostResultAsync(turnId, callId, new ToolResultPost { Text = "running" });
        (await running.EndedAsync()).Steered.Should().BeEmpty();
        fx.Scheduler.Requests.Last().Messages.Should().NotContain(m => m.Content.Contains("never mind that"));
    }

    [Fact]
    public async Task A_steer_the_turn_ended_without_taking_waits_as_a_queued_message()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Hang());
        await using var running = await fx.OpenTurnAsync(hash, messageId: "m1", prompt: "how is terraria");
        var turnId = running.Id;
        await fx.Scheduler.WaitForRequestsAsync(1);
        (await SendAsync(fx, hash, "m2", "and factorio?", InputDeliveries.Steer)).Input.Delivery.Should().Be(InputDeliveries.Steer);

        using var client = fx.Client();
        fx.Core.Cancel("kgsm", turnId);
        await running.EndedAsync();

        await Eventually.Holds(async () => (await WorkAsync(fx)).Queued.Count == 1, "the steer is due as a queued message");
        (await InboxAsync(fx)).Inputs.Single().Delivery.Should().Be(InputDeliveries.Queue);
    }

    [Fact]
    public async Task A_conversation_refuses_messages_past_what_its_inbox_holds()
    {
        await using var fx = new HarnessFixture(new Dictionary<string, string?>
        {
            ["Harness:MaxQueuedTurnsPerConversation"] = "1",
        });
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Hang());
        await using var running = await fx.OpenTurnAsync(hash, messageId: "m1");
        // Past its first model call, so the turn takes nothing more until that answers.
        await fx.Scheduler.WaitForRequestsAsync(1);

        await SendAsync(fx, hash, "m2", "one");
        await SendAsync(fx, hash, "m3", "two");
        var refused = await HarnessFixture.RefusedAsync(() => fx.OpenTurnAsync(hash, messageId: "m4", prompt: "three"));

        refused.Status.Should().Be(409);
        refused.Code
            .Should().Be(HarnessErrors.QueueFull);
        await using var elsewhere = await fx.OpenTurnAsync(hash, messageId: "m5", conversation: "other");
    }

    [Fact]
    public async Task A_delivery_that_is_neither_steer_nor_queue_is_a_bad_request()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        var stream = await HarnessFixture.RefusedAsync(() => fx.OpenTurnAsync(hash, terms: new AcpTerms { Delivery = "later" }));

        stream.Code.Should().Be("rpc-32602");
    }

    [Fact]
    public async Task A_halt_stops_the_agent_s_turns_and_starts_nothing_that_waited_behind_them()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var (running, _, _) = await WaitingOnACallAsync(fx, hash);
        await using var _stream = running;
        (await SendAsync(fx, hash, "m2", "then factorio")).Input.Delivery.Should().Be(InputDeliveries.Queue);

        using var client = fx.Client();
        (await client.PostAsync(HarnessRoutes.Halt, null)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await running.EndedAsync()).End.Code.Should().Be("cancelled");
        (await InboxAsync(fx)).Inputs.Should().BeEmpty();
        (await WorkAsync(fx)).Queued.Should().BeEmpty();

        // The agent is not shut: the next thing it is told runs.
        fx.Scheduler.Enqueue(Steps.Say("Here."));
        await using var next = await fx.OpenTurnAsync(hash, messageId: "m3", prompt: "are you there");
        (await next.EndedAsync()).Reply.Should().Be("Here.");
    }
}
