using System.Net;
using System.Net.Http.Json;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Harness.Monitors;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tests;

/// <summary>Rewinding a conversation in place: what the reads skip, what stays in the store, and what the model is told.</summary>
public class RewindTests
{
    private const string Una = "user-1";
    private const string Plugin = "kgsm";

    private static readonly PluginProfile Profile = Profiles.Kgsm(
        Profiles.Tool("get_status"),
        Profiles.Tool("set_motd", ToolClasses.Reversible));

    private static async Task<IReadOnlyList<Frame>> SayAsync(
        HarnessFixture fx, string hash, string conversation, string prompt, long? rewindThrough = null)
    {
        fx.Scheduler.Enqueue(Steps.Say("ok"));
        await using var stream = await fx.OpenTurnAsync(
            hash, messageId: Guid.NewGuid().ToString("N"), prompt: prompt, conversation: conversation,
            shape: r => r.RewindThrough = rewindThrough);
        return await stream.ReadToEndAsync();
    }

    private static async Task<ConversationHistory> ReadAsync(HarnessFixture fx, string id = "c1")
    {
        using var client = fx.Client();
        return (await client.GetFromJsonAsync(HarnessRoutes.Conversation(Una, id), AgentContractsJsonContext.Default.ConversationHistory))!;
    }

    private static async Task<IReadOnlyList<string>> PromptsAsync(HarnessFixture fx, string id = "c1") =>
        [.. (await ReadAsync(fx, id)).Entries.Where(e => e.Turn is not null).Select(e => e.Turn!.Prompt)];

    private static async Task<long> RecordOfAsync(HarnessFixture fx, string prompt, string id = "c1") =>
        (await ReadAsync(fx, id)).Entries.Single(e => e.Turn?.Prompt == prompt).RecordId;

    private static string ModelRead(HarnessFixture fx) =>
        string.Join("\n", fx.Scheduler.Requests.Last().Messages.Select(m => m.Content));

    private static IConversationStore Store(HarnessFixture fx) => fx.Services.GetRequiredService<IConversationStore>();

    private static string KeyOf(string id) => ConversationKeys.Of(Una, id);

    [Fact]
    public async Task A_rewound_turn_is_gone_from_history_and_the_model_and_stays_in_the_store()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile);
        await SayAsync(fx, hash, "c1", "one");
        await SayAsync(fx, hash, "c1", "two");
        await SayAsync(fx, hash, "c1", "three");
        var kept = await RecordOfAsync(fx, "one");

        await SayAsync(fx, hash, "c1", "two again", rewindThrough: kept);

        var history = await ReadAsync(fx);
        history.Entries.Select(e => e.Turn!.Prompt).Should().Equal("one", "two again");
        history.Entries.Select(e => e.Edited == true).Should().Equal(false, true);
        var model = ModelRead(fx);
        model.Should().Contain("one").And.Contain("two again").And.NotContain("three").And.NotContain("\"two\"");
        fx.Scheduler.Requests.Last().Messages.Select(m => m.Content).Should().NotContain("two");

        var stored = await Store(fx).ListTurnsAsync(Plugin);
        stored.Select(e => e.Turn!.UserPrompt).Should().Equal("one", "two", "three", "two again");
    }

    [Fact]
    public async Task A_turn_that_sends_the_replaced_message_again_unchanged_is_a_retry_and_is_not_marked_edited()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile);
        await SayAsync(fx, hash, "c1", "one");
        await SayAsync(fx, hash, "c1", "two");
        var kept = await RecordOfAsync(fx, "one");

        await SayAsync(fx, hash, "c1", "two", rewindThrough: kept);
        (await ReadAsync(fx)).Entries.Select(e => e.Edited == true).Should().Equal(false, false);

        await SayAsync(fx, hash, "c1", "two reworded", rewindThrough: kept);
        (await ReadAsync(fx)).Entries.Select(e => e.Edited == true).Should().Equal(false, true);
    }

    private static async Task ChangeAsync(HarnessFixture fx, string hash, string conversation, string prompt, string handle, string summary)
    {
        fx.Scheduler.Enqueue(Steps.Call(("set_motd", """{"name":"x"}""")), Steps.Say("ok"));
        await using var stream = await fx.OpenTurnAsync(hash, messageId: Guid.NewGuid().ToString("N"), prompt: prompt, conversation: conversation);
        var (called, before) = await stream.UntilAsync(FrameTypes.ToolCalled);
        (await fx.PostResultAsync(before.First().Str("turnId")!, called.Str("callId")!, new ToolResultPost
        {
            Text = "done",
            Pending = new Agent.Contracts.PendingConfirmation
            {
                Handle = handle, Kind = ConfirmationKinds.Change, Verb = "set", Subject = "motd", Target = "motd",
                Summary = summary, ExpiresAt = DateTimeOffset.MaxValue,
            },
        })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        await stream.ReadToEndAsync();
    }

    [Fact]
    public async Task A_branch_that_was_taken_back_reads_what_holds_from_its_parent_and_from_the_rewind_each_under_its_own_lead()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile);
        await SayAsync(fx, hash, "c1", "hello");
        var cut = await RecordOfAsync(fx, "hello");
        await ChangeAsync(fx, hash, "c1", "parent change", "parent-1", "Set the motd to Hello.");
        using (var client = fx.Client())
            (await client.PostAsJsonAsync(
                HarnessRoutes.Branches(Una, "c1"), new BranchConversationRequest { ConversationId = "b1", ThroughRecordId = cut },
                AgentContractsJsonContext.Default.BranchConversationRequest)).EnsureSuccessStatusCode();
        await ChangeAsync(fx, hash, "b1", "branch change", "branch-1", "Set the slots to 4.");

        await SayAsync(fx, hash, "b1", "start over", rewindThrough: 0);

        ModelRead(fx).Should().Contain(
            "<since_your_last_reply>\n"
            + "This conversation branched from another one before this message. These happened there afterwards and still hold:\n"
            + "- Your change: Set the motd to Hello. It was made and stands.\n"
            + "This conversation was taken back to an earlier message. These happened after it and still hold:\n"
            + "- Your change: Set the slots to 4. It was made and stands.\n"
            + "</since_your_last_reply>");
    }

    [Fact]
    public async Task Rewinds_compose_and_a_turn_an_earlier_rewind_took_back_cannot_be_the_cut()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile);
        await SayAsync(fx, hash, "c1", "a");
        await SayAsync(fx, hash, "c1", "b");
        await SayAsync(fx, hash, "c1", "c");
        var (a, b) = (await RecordOfAsync(fx, "a"), await RecordOfAsync(fx, "b"));
        var c = await RecordOfAsync(fx, "c");

        await SayAsync(fx, hash, "c1", "d", rewindThrough: b);
        (await PromptsAsync(fx)).Should().Equal("a", "b", "d");

        await using (var refused = await fx.OpenTurnAsync(
            hash, messageId: "taken-back", prompt: "x", shape: r => r.RewindThrough = c))
            refused.Status.Should().Be(HttpStatusCode.BadRequest);

        await SayAsync(fx, hash, "c1", "e", rewindThrough: a);
        (await PromptsAsync(fx)).Should().Equal("a", "e");
        (await Store(fx).ListTurnsAsync(Plugin)).Should().HaveCount(5);
    }

    [Fact]
    public async Task A_checkpoint_written_after_the_cut_stops_applying_and_one_before_it_still_does()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile);
        await SayAsync(fx, hash, "c1", "a");
        await Store(fx).AddCheckpointAsync(Plugin, KeyOf("c1"), "EARLY-SUMMARY");
        await SayAsync(fx, hash, "c1", "b");
        await SayAsync(fx, hash, "c1", "c");
        await Store(fx).AddCheckpointAsync(Plugin, KeyOf("c1"), "LATE-SUMMARY");
        await SayAsync(fx, hash, "c1", "d");
        ModelRead(fx).Should().Contain("LATE-SUMMARY").And.NotContain("EARLY-SUMMARY");

        await SayAsync(fx, hash, "c1", "e", rewindThrough: await RecordOfAsync(fx, "b"));

        var model = ModelRead(fx);
        model.Should().NotContain("LATE-SUMMARY").And.Contain("EARLY-SUMMARY");
        fx.Scheduler.Requests.Last().Messages.Select(m => m.Content).Should().Contain(m => m.Split("\n\n", 2)[0] == "b");
        (await ReadAsync(fx)).Entries.Where(e => e.Kind == HistoryEntryKinds.Checkpoint)
            .Select(e => e.CheckpointSummary).Should().Equal("EARLY-SUMMARY");
    }

    [Fact]
    public async Task A_turn_running_on_the_conversation_is_stopped_by_a_rewind()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile);
        fx.Scheduler.Enqueue(Steps.Hang());
        await using var running = await fx.OpenTurnAsync(hash, messageId: "m1", prompt: "first");
        await fx.Scheduler.WaitForRequestsAsync(1);

        fx.Scheduler.Enqueue(Steps.Say("fresh"));
        await using var rewinding = await fx.OpenTurnAsync(hash, messageId: "m2", prompt: "second", shape: r => r.RewindThrough = 0);
        var frames = await rewinding.ReadToEndAsync();

        frames.Should().Contain(f => f.Type == FrameTypes.TurnFinal);
        (await running.ReadToEndAsync()).Should().Contain(f => f.Type == FrameTypes.TurnError && f.Str("code") == "cancelled");
        (await PromptsAsync(fx)).Should().Equal("second");
        (await Store(fx).ListTurnsAsync(Plugin)).Should().HaveCount(2, "the stopped turn is kept");
        using var client = fx.Client();
        (await client.GetFromJsonAsync(HarnessRoutes.Conversations(Una), AgentContractsJsonContext.Default.ConversationList))!
            .Conversations.Should().ContainSingle().Which.Title.Should().Be("second", "the title comes from the first turn the conversation shows");
    }

    [Fact]
    public async Task A_cut_that_names_no_turn_of_the_conversation_is_a_bad_request_and_writes_nothing()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile);
        await SayAsync(fx, hash, "c1", "mine");
        await SayAsync(fx, hash, "other", "someone else's");
        var requests = fx.Scheduler.Requests.Count;

        foreach (var cut in new[] { 9999L, await RecordOfAsync(fx, "someone else's", "other") })
        {
            await using var refused = await fx.OpenTurnAsync(hash, messageId: $"m{cut}", prompt: "again", shape: r => r.RewindThrough = cut);
            refused.Status.Should().Be(HttpStatusCode.BadRequest);
            (await refused.Response.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.HarnessError))!.Error
                .Should().Be(HarnessErrors.RewindUnknown);
        }

        (await Store(fx).GetRewindAsync(Plugin, KeyOf("c1"))).Should().BeNull();
        (await PromptsAsync(fx)).Should().Equal("mine");
        fx.Scheduler.Requests.Count.Should().Be(requests, "no turn started");
    }

    [Fact]
    public async Task A_branch_rewinds_through_a_turn_it_inherits_and_the_original_rewinding_later_does_not_change_it()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile);
        await SayAsync(fx, hash, "c1", "a");
        await SayAsync(fx, hash, "c1", "b");
        var (a, b) = (await RecordOfAsync(fx, "a"), await RecordOfAsync(fx, "b"));
        using (var client = fx.Client())
            (await client.PostAsJsonAsync(
                HarnessRoutes.Branches(Una, "c1"), new BranchConversationRequest { ConversationId = "b1", ThroughRecordId = b },
                AgentContractsJsonContext.Default.BranchConversationRequest)).EnsureSuccessStatusCode();
        await SayAsync(fx, hash, "b1", "own");

        await SayAsync(fx, hash, "b1", "retried", rewindThrough: a);
        await SayAsync(fx, hash, "c1", "x", rewindThrough: a);

        (await PromptsAsync(fx, "b1")).Should().Equal("a", "retried");
        (await PromptsAsync(fx, "c1")).Should().Equal("a", "x");

        await SayAsync(fx, hash, "b1", "kept alone");
        await SayAsync(fx, hash, "c1", "y", rewindThrough: 0);
        (await PromptsAsync(fx, "b1")).Should().Equal("a", "retried", "kept alone");
    }

    [Fact]
    public async Task The_first_turn_after_a_rewind_reads_what_still_holds_after_the_cut()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile);
        await SayAsync(fx, hash, "c1", "hello");
        var cut = await RecordOfAsync(fx, "hello");
        fx.Clock.Advance(TimeSpan.FromMinutes(1));

        var monitor = new MonitorRecord
        {
            Id = "m_test", Plugin = "kgsm", Subject = Una, DisplayName = "Una", ConversationId = "c1", Zone = "UTC",
            Description = "Morning check", Prompt = "Check every server", Source = MonitorSources.Clock, ClockKind = ClockKinds.Cron, Cron = "0 8 * * *",
            Arguments = System.Text.Json.JsonSerializer.SerializeToElement(new Dictionary<string, string>()), CreatedAt = fx.Clock.GetUtcNow(),
        };
        await fx.Services.GetRequiredService<TheKrystalShip.Llm.Interfaces.IMonitorStore>().SaveAsync(monitor);

        await SayAsync(fx, hash, "c1", "never mind", rewindThrough: cut);

        ModelRead(fx).Should().Contain(
            "<since_your_last_reply>\n"
            + "This conversation was taken back to an earlier message. These happened after it and still hold:\n"
            + $"- Your monitor: Morning check ({monitor.Id}). It stands.\n"
            + "</since_your_last_reply>");

        await SayAsync(fx, hash, "c1", "and then");
        var messages = fx.Scheduler.Requests.Last().Messages;
        messages[^1].Content.Should().NotContain("taken back", "the next turn's reminder does not say it again");
        messages.Count(m => m.Content.Contains("taken back")).Should().Be(1, "the turn it was sent with replays it as the model read it");
    }

    [Fact]
    public async Task The_memory_review_counts_only_the_turns_the_conversation_still_shows()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile);
        for (var n = 1; n <= 9; n++)
            await SayAsync(fx, hash, "c1", $"message {n}");
        await fx.Services.GetRequiredService<LocalHarness>().ReviewsIdleAsync();
        var before = fx.Scheduler.Requests.Count;

        await SayAsync(fx, hash, "c1", "message 10", rewindThrough: await RecordOfAsync(fx, "message 1"));
        await fx.Services.GetRequiredService<LocalHarness>().ReviewsIdleAsync();

        fx.Scheduler.Requests.Count.Should().Be(before + 1, "two turns are shown, so the tenth is not reached and no review ran");
    }
}
