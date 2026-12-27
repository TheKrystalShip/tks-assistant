using System.Net;
using System.Net.Http.Json;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// A turn the harness gave up after it called a tool, as it does when it shuts down, stays unfinished. A request that resumes it continues
/// from its steps, a message resumes it with the message steered in, and a restart of the harness leaves the same state.
/// </summary>
public class ResumeTests
{
    private const string Una = "user-1";
    private const string Call = """{"name":"terraria-1"}""";

    /// <summary>
    /// Opens a turn that calls a tool, and stops it as a harness shutting down does before the tool answers; returns once
    /// the harness has given up the turn, so the conversation holds a turn with its call and no end.
    /// </summary>
    private static async Task CutAtTheCallAsync(HarnessFixture fx, string hash, string conversation = "c1", string messageId = "m1")
    {
        fx.Scheduler.Enqueue(Steps.Call(("get_status", Call)));
        var stream = await fx.OpenTurnAsync(hash, messageId: messageId, prompt: "how is terraria", conversation: conversation);
        var _ = await stream.CalledAsync();
        fx.Abandon(stream.Id);
        await stream.DisposeAsync();

        using var client = fx.Client();
        using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (true)
        {
            var running = fx.Core.RunningTurnsOf("kgsm", Una);
            if (running!.Turns.Count == 0)
                return;
            await Task.Delay(20, patience.Token);
        }
    }

    private static async Task<ConversationHistory> HistoryAsync(HarnessFixture fx, string conversation = "c1")
    {
        using var client = fx.Client();
        return (await client.GetFromJsonAsync(
            HarnessRoutes.Conversation(Una, conversation), AgentContractsJsonContext.Default.ConversationHistory))!;
    }

    [Fact]
    public async Task A_turn_abandoned_after_its_call_is_in_the_history_as_unfinished_with_its_prompt_and_no_reply()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        await CutAtTheCallAsync(fx, hash);

        var entry = (await HistoryAsync(fx)).Entries.Should().ContainSingle().Subject;
        entry.Kind.Should().Be("turn");
        entry.RecordId.Should().Be(0);
        entry.Turn!.Outcome.Should().Be("unfinished");
        entry.Turn.Prompt.Should().Be("how is terraria");
        entry.Turn.Final.Should().BeNull();
    }

    [Fact]
    public async Task A_resume_continues_the_turn_without_running_its_call_again_and_tells_the_model_it_was_cut_off()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await CutAtTheCallAsync(fx, hash);
        fx.Scheduler.Enqueue(Steps.Say("I do not know whether it ran."));

        await using var stream = await fx.OpenTurnAsync(hash, messageId: "m2", prompt: "", terms: new AcpTerms { Resume = true });
        var frames = await stream.EndedAsync();
        stream.Handed.Should().BeEmpty();
        frames.Calls.Should().BeEmpty();
        frames.StopReason.Should().Be("end_turn");
        frames.Reply.Should().Be("I do not know whether it ran.");
        frames.End.Outcome.Should().Be("ok");
        frames.Updates.Single(u => u.Beside?.Turn?.Resumed is not null).Beside!.Turn!.Resumed.Should().Be(1);

        var sent = fx.Scheduler.Requests.Last().Messages;
        sent.Where(m => m.Role == LlmRole.User).Select(m => m.Content).Should().ContainSingle().Which.Should().Contain("how is terraria");
        sent.Single(m => m.Role == LlmRole.Tool).Content.Should().Contain("cut off before this call answered");

        var entry = (await HistoryAsync(fx)).Entries.Should().ContainSingle().Subject;
        entry.RecordId.Should().Be(frames.End.RecordId).And.BeGreaterThan(0);
        entry.Turn!.Outcome.Should().Be("ok");
        entry.Turn.Final.Should().Be("I do not know whether it ran.");
        entry.Turn.Tools.Should().ContainSingle().Which.IsError.Should().BeTrue();
        entry.Turn.Resumes.Should().ContainSingle().Which.After.Should().Be(1);
    }

    [Fact]
    public async Task A_resume_of_a_conversation_whose_last_turn_ended_is_nothing_to_resume()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Say("Hello."));
        await using (var first = await fx.OpenTurnAsync(hash))
            await first.EndedAsync();

        var stream = await HarnessFixture.RefusedAsync(() => fx.OpenTurnAsync(hash, messageId: "m2", prompt: "", terms: new AcpTerms { Resume = true }));

        stream.Code
            .Should().Be(HarnessErrors.NothingToResume);
    }

    [Fact]
    public async Task A_resume_carries_no_prompt()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        var stream = await HarnessFixture.RefusedAsync(() => fx.OpenTurnAsync(hash, prompt: "again", terms: new AcpTerms { Resume = true }));

        stream.Code.Should().Be("rpc-32602");
        stream.Message.Should().Contain("carries nothing of its own");
    }

    [Fact]
    public async Task A_resume_of_a_conversation_a_turn_is_running_on_is_refused()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Call(("get_status", Call)));
        await using var running = await fx.OpenTurnAsync(hash, messageId: "m1", prompt: "how is terraria");
        var called = await running.CalledAsync();
        fx.Scheduler.Enqueue(Steps.Say("done"));

        var refused = await HarnessFixture.RefusedAsync(() => fx.OpenTurnAsync(hash, messageId: "m2", prompt: "", terms: new AcpTerms { Resume = true }));
        (refused.Status, refused.Code).Should().Be((409, HarnessErrors.TurnRunning));

        // The running turn goes on as it was.
        (await fx.PostResultAsync(running.Id, called.CallId, new ToolResultPost { Text = "running" }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await running.EndedAsync()).StopReason.Should().Be("end_turn");
    }

    [Fact]
    public async Task A_message_on_an_unfinished_conversation_resumes_the_turn_with_the_message_steered_in()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await CutAtTheCallAsync(fx, hash);
        fx.Scheduler.Enqueue(Steps.Say("Yes."));

        await using (var stream = await fx.OpenTurnAsync(hash, messageId: "m2", prompt: "never mind, are you there?"))
            (await stream.EndedAsync()).Steered.Should().NotBeEmpty();

        var turn = (await HistoryAsync(fx)).Entries.Should().ContainSingle().Subject.Turn!;
        turn.Outcome.Should().Be("ok");
        turn.Prompt.Should().Be("how is terraria");
        turn.Steers.Should().ContainSingle().Which.Text.Should().Be("never mind, are you there?");
        var sent = fx.Scheduler.Requests.Last().Messages;
        sent.Should().Contain(m => m.ToolCalls != null && m.ToolCalls.Count > 0 && m.ToolCalls[0].Name.Name == "get_status");
        sent[^1].Role.Should().Be(LlmRole.User);
        sent[^1].Content.Should().Be(TheKrystalShip.Llm.Agent.SteerMarker.Wrap("never mind, are you there?"));
    }

    [Fact]
    public async Task A_harness_restarted_in_the_middle_of_a_turn_leaves_the_turn_unfinished_and_resumable()
    {
        var database = Path.Combine(Path.GetTempPath(), "harness-restart-" + Guid.NewGuid().ToString("N") + ".db");
        var settings = new Dictionary<string, string?> { ["Conversation:DatabasePath"] = database };
        try
        {
            await using (var before = new HarnessFixture(settings))
                await CutAtTheCallAsync(before, await before.RegisterAsync(Profiles.Kgsm()));

            await using var after = new HarnessFixture(settings);
            var hash = await after.RegisterAsync(Profiles.Kgsm());
            (await HistoryAsync(after)).Entries.Single().Turn!.Outcome.Should().Be("unfinished");
            after.Scheduler.Enqueue(Steps.Say("Back."));

            await using var stream = await after.OpenTurnAsync(hash, messageId: "m2", prompt: "", terms: new AcpTerms { Resume = true });
            (await stream.EndedAsync()).Reply.Should().Be("Back.");
            (await HistoryAsync(after)).Entries.Should().ContainSingle().Which.Turn!.Outcome.Should().Be("ok");
        }
        finally
        {
            foreach (var suffix in new[] { "", "-wal", "-shm" })
                try { File.Delete(database + suffix); } catch { /* best-effort temp cleanup */ }
        }
    }

    [Fact]
    public async Task A_resumed_turn_keeps_the_message_id_of_the_request_that_started_it()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await CutAtTheCallAsync(fx, hash);
        (await HistoryAsync(fx)).Entries.Should().ContainSingle().Which.Turn!.MessageId.Should().Be("m1");

        fx.Scheduler.Enqueue(Steps.Say("I do not know whether it ran."));
        await using (var stream = await fx.OpenTurnAsync(hash, messageId: "m2", prompt: "", terms: new AcpTerms { Resume = true }))
            await stream.EndedAsync();

        (await HistoryAsync(fx)).Entries.Should().ContainSingle().Which.Turn!.MessageId.Should().Be("m1");
    }

    private static async Task<PluginWork> WorkAsync(HarnessFixture fx)
    {
        return await fx.Services.GetRequiredService<LocalHarness>().WorkAsync("kgsm");
    }

    [Fact]
    public async Task Work_lists_a_running_turn_with_its_person_and_profile_and_an_unfinished_conversation_to_resume()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await CutAtTheCallAsync(fx, hash, conversation: "c-left");
        fx.Scheduler.Enqueue(Steps.Call(("get_status", Call)));
        await using var running = await fx.OpenTurnAsync(hash, messageId: "m-run", conversation: "c-run");
        await running.CalledAsync();

        var work = await WorkAsync(fx);

        var turn = work.Running.Should().ContainSingle().Subject;
        turn.ConversationId.Should().Be("c-run");
        turn.Subject.Should().Be(Una);
        turn.DisplayName.Should().Be("Una");
        var left = work.Unfinished.Should().ContainSingle().Subject;
        left.ConversationId.Should().Be("c-left");
        left.Subject.Should().Be(Una);
        left.MessageId.Should().Be("m1");
    }

    [Fact]
    public async Task Work_leaves_out_a_conversation_whose_unfinished_turn_was_resumed_or_hidden()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await CutAtTheCallAsync(fx, hash, conversation: "c-a");
        await CutAtTheCallAsync(fx, hash, conversation: "c-b", messageId: "m-b");
        fx.Scheduler.Enqueue(Steps.Say("Back."));
        await using (var resumed = await fx.OpenTurnAsync(hash, messageId: "m2", prompt: "", conversation: "c-a", terms: new AcpTerms { Resume = true }))
            await resumed.EndedAsync();
        using (var client = fx.Client())
            await fx.DeleteConversationAsync(Una, "c-b");

        (await WorkAsync(fx)).Unfinished.Should().BeEmpty();
    }

    [Fact]
    public async Task A_resumed_turn_began_when_its_first_run_did()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await CutAtTheCallAsync(fx, hash);
        var turns = fx.Services.GetRequiredService<Turns.TurnManager>();
        var first = turns.LatestOn("kgsm", Una, "c1")!;
        fx.Clock.Advance(TimeSpan.FromMinutes(5));
        fx.Scheduler.Enqueue(Steps.Say("Done."));

        await using (var stream = await fx.OpenTurnAsync(hash, messageId: "m2", prompt: "", terms: new AcpTerms { Resume = true }))
            await stream.EndedAsync();

        var second = turns.LatestOn("kgsm", Una, "c1")!;
        second.Id.Should().NotBe(first.Id);
        second.BeganAt.Should().BeCloseTo(first.StartedAt, TimeSpan.FromMilliseconds(1));
        second.BeganAt.Should().BeBefore(second.StartedAt);
    }
}
