using System.Net.Http.Json;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Assistant;
using TheKrystalShip.Harness.Monitors;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;
using TheKrystalShip.Testing;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// How a turn nobody started ends: silent when it replies the marker and nothing else, and held until the person's quiet
/// hours end. A monitor's change wakes it. Time is the fixture's clock, which a test moves.
/// </summary>
public class UnattendedEndTests
{
    private const string Una = McpWorld.Subject;

    // A monitor of any change to the book, made with the person's leave.
    private static async Task WatchAsync(McpWorld world, string hash)
    {
        world.Harness.Scheduler.Enqueue(
            Steps.Call((MonitorTool.Name, """{"description":"The book changes","watch":"recipe_count()","prompt":"Tell me what changed.","repeat":false}""")), Steps.Say("Watching it."));
        await using var stream = await world.Harness.OpenTurnAsync(hash, "m1", "tell me when", "c1", agent: "sample");
        var asked = await stream.AskedAsync();
        await world.AnswerAskAsync(stream.Id, asked.Request.RequestId, PermissionReplies.Once);
        await stream.EndedAsync();
    }

    // The book changes, the monitor wakes its conversation, and the turn nobody started replies this and ends.
    private static async Task<TurnEndedEvent> WakeAndEndAsync(McpWorld world, string reply)
    {
        await using var follower = await world.FollowAsync(Una);
        world.Recipes.Delete("ramen");
        var asked = world.Harness.Scheduler.Requests.Count;
        world.Harness.Scheduler.Enqueue(Steps.Say(reply));
        world.Harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await world.Harness.Services.GetRequiredService<MonitorDriver>().PassAsync(world.Harness.Clock.GetUtcNow(), CancellationToken.None);
        await world.Harness.Services.GetRequiredService<WorkDriver>().PassAsync(CancellationToken.None);
        await world.Harness.Scheduler.WaitForRequestsAsync(asked + 1);
        var started = await follower.HappenedAsync<TurnStartedEvent>(t => t.Unattended == true);
        return await follower.HappenedAsync<TurnEndedEvent>(t => t.TurnId == started.TurnId);
    }

    [Fact]
    public async Task An_unattended_run_that_replies_exactly_SILENT_delivers_nothing_and_is_recorded_as_silent()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        await WatchAsync(world, hash);

        var ended = await WakeAndEndAsync(world, "[SILENT]");

        ended.Silent.Should().BeTrue();
        ended.NotifyAfter.Should().BeNull();
        world.Harness.Scheduler.Requests.Last().Messages.Last(m => m.Role == LlmRole.User).Content
            .Should().Contain("reply with exactly [SILENT]", "the run reads what the marker is for");
        using var client = world.Client();
        var history = (await client.GetFromJsonAsync(HarnessRoutes.Conversation(Una, "c1"), AgentContractsJsonContext.Default.ConversationHistory))!;
        history.Entries.Last().Turn!.Silent.Should().BeTrue("the run is recorded, and a surface folds it into one quiet line");
        history.Entries.Last().Turn!.Final.Should().Be("[SILENT]");
    }

    [Fact]
    public async Task A_reply_that_only_holds_the_marker_is_not_silent()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        await WatchAsync(world, hash);

        var ended = await WakeAndEndAsync(world, "Nothing to say. [SILENT]");

        (ended.Silent == true).Should().BeFalse();
    }

    [Fact]
    public async Task An_unattended_runs_end_inside_the_persons_quiet_hours_is_held_until_they_end()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        await WatchAsync(world, hash);
        await world.Harness.Services.GetRequiredService<IPersonStore>().WriteFactAsync(
            Una, new PersonFactRecord(QuietHours(), "13:00-18:00", null, world.Harness.Clock.GetUtcNow(), null, "sample"));

        var ended = await WakeAndEndAsync(world, "Crepes were added.");

        var until = new DateTimeOffset(2026, 10, 9, 18, 0, 0, TimeSpan.Zero);
        ended.NotifyAfter.Should().Be(until);
        (ended.Silent == true).Should().BeFalse("it has something to tell, which waits");

        // The harness owes the person that end, due when their hours do.
        using var client = world.Client();
        var runId = ended.TurnId;
        (await client.GetFromJsonAsync(HarnessRoutes.Notices(Una), AgentContractsJsonContext.Default.NoticeList))!.Notices
            .Should().NotContain(n => n.Id == runId, "the person's quiet hours have not ended");
        await using var late = await world.FollowAsync(Una);
        world.Harness.Clock.Advance(until - world.Harness.Clock.GetUtcNow() + TimeSpan.FromMinutes(1));
        var book = world.Harness.Services.GetRequiredService<Notices.NoticeBook>();
        book.PublishDue(world.Harness.Clock.GetUtcNow());
        var notice = (await client.GetFromJsonAsync(HarnessRoutes.Notices(Una), AgentContractsJsonContext.Default.NoticeList))!.Notices
            .Should().ContainSingle(n => n.Id == runId).Subject;
        (notice.Kind, notice.NotBefore, notice.Outcome).Should().Be((NoticeKinds.TurnEnded, until, TurnEndOutcomes.Ok));
        await late.HappenedAsync<NoticeDueEvent>(d => d.NoticeId == runId);
    }

    [Fact]
    public async Task A_run_ending_outside_the_quiet_hours_is_not_held()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        await WatchAsync(world, hash);
        await world.Harness.Services.GetRequiredService<IPersonStore>().WriteFactAsync(
            Una, new PersonFactRecord(QuietHours(), "22:00-07:00", null, world.Harness.Clock.GetUtcNow(), null, "sample"));

        var ended = await WakeAndEndAsync(world, "Crepes were added.");

        ended.NotifyAfter.Should().BeNull();
    }

    private static string QuietHours() => Turns.QuietHours.Field;
}
