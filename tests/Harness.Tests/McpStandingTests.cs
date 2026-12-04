extern alias Sample;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

using Microsoft.Extensions.DependencyInjection;

using Sample::TheKrystalShip.Agent.Mcp.Sample;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Assistant;
using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Harness.Schedules;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// Work nobody watches runs only for a person the harness may act for: it holds their grant and they still hold the agent's
/// product. What waits for a person it may not act for is held as suspended, says so once in its conversation, and goes on
/// when they are back.
/// </summary>
public class McpStandingTests
{
    private const string Una = "user-1";
    private const string NotInstalled = "no longer have access";

    private static async Task<ScheduleSpec> ScheduleAsync(McpWorld world, ScheduleCheck? check = null)
    {
        var due = world.Harness.Clock.GetUtcNow().AddMinutes(10);
        var spec = new ScheduleSpec(
            "s_test", "Check the book", "Tell me what is in the book.", ScheduleKinds.Once, due, null, null, "UTC",
            check, null, Una, "Una", world.Harness.Clock.GetUtcNow());
        await world.Harness.Services.GetRequiredService<IConversationStore>().AddScheduleAsync(
            "sample", ConversationKeys.Of(Una, "c1"), spec);
        return spec;
    }

    private static Task FireAsync(McpWorld world) =>
        world.Harness.Services.GetRequiredService<ScheduleBook>().FireDueAsync(world.Harness.Clock.GetUtcNow(), CancellationToken.None);

    private static Task PassAsync(McpWorld world) => world.Harness.Services.GetRequiredService<WorkDriver>().PassAsync(CancellationToken.None);

    // Read from the harness itself: a person who lost the product is refused its routes, which is the point.
    private static async Task<IReadOnlyList<ScheduleRunInfo>> RunsAsync(McpWorld world) =>
        (await world.Harness.Services.GetRequiredService<ScheduleBook>().OfAsync("sample", Una, "c1", CancellationToken.None)).Single().Runs;

    private static async Task<ConversationHistory> HistoryAsync(McpWorld world) =>
        (await world.Harness.Services.GetRequiredService<LocalHarness>()
            .ReadConversationAsync("sample", Una, "c1", world.Harness.Clock.GetUtcNow(), CancellationToken.None)).Value!;

    // The entitlement the harness holds lapses with the clock, so a test moves it past the minute a lookup is trusted.
    private static void Lapse(McpWorld world) => world.Harness.Clock.Advance(TimeSpan.FromMinutes(2));

    [Fact]
    public async Task A_schedule_due_while_the_person_no_longer_holds_the_product_is_suspended_says_so_in_its_conversation_and_fires_when_they_are_back()
    {
        await using var world = new McpWorld();
        await world.ReadyAsync();
        await ScheduleAsync(world);
        world.Identity.Holds = _ => [];
        world.Harness.Clock.Advance(TimeSpan.FromHours(3));

        await FireAsync(world);
        await FireAsync(world);

        var suspended = (await RunsAsync(world)).Should().ContainSingle().Subject;
        suspended.Outcome.Should().Be(ScheduleOutcomes.Suspended);
        suspended.Detail.Should().Contain(NotInstalled);
        var notice = (await HistoryAsync(world)).Entries.Should().ContainSingle(e => e.Kind == HistoryEntryKinds.Notice).Subject;
        notice.Notice.Should().Be($"The schedule Check the book is suspended: {suspended.Detail}.");
        notice.CreatedAt.Should().Be(suspended.At);
        (await world.Harness.Services.GetRequiredService<LocalHarness>().WorkAsync("sample")).Queued.Should().BeEmpty();

        Lapse(world);
        world.Identity.Holds = _ => ["sample"];
        await FireAsync(world);

        (await RunsAsync(world)).Select(r => r.Outcome).Should().Equal(ScheduleOutcomes.Suspended, ScheduleOutcomes.Missed);
        (await world.Harness.Services.GetRequiredService<LocalHarness>().WorkAsync("sample")).Queued.Should().ContainSingle();
    }

    [Fact]
    public async Task A_schedule_suspended_by_an_ended_grant_says_so_in_its_conversation_too()
    {
        await using var world = new McpWorld();
        await world.ReadyAsync();
        await ScheduleAsync(world);
        world.Grants.Ended(Una, "revoked");
        world.Harness.Clock.Advance(TimeSpan.FromHours(3));

        await FireAsync(world);

        (await HistoryAsync(world)).Entries.Single(e => e.Kind == HistoryEntryKinds.Notice).Notice
            .Should().Contain("The schedule Check the book is suspended").And.Contain("sign in again");
    }

    [Fact]
    public async Task A_wake_held_for_a_person_who_lost_the_product_is_not_started_and_the_schedule_says_so_once()
    {
        await using var world = new McpWorld();
        await world.ReadyAsync();
        await ScheduleAsync(world);
        world.Harness.Clock.Advance(TimeSpan.FromMinutes(11));
        await FireAsync(world);
        Lapse(world);
        world.Identity.Holds = _ => [];

        await PassAsync(world);
        await PassAsync(world);

        world.Harness.Scheduler.Requests.Should().BeEmpty("the model was never asked");
        (await world.Harness.Services.GetRequiredService<LocalHarness>().WorkAsync("sample")).Queued.Should().ContainSingle("the wake waits");
        (await RunsAsync(world)).Count(r => r.Outcome == ScheduleOutcomes.Suspended).Should().Be(1);

        Lapse(world);
        world.Identity.Holds = _ => ["sample"];
        world.Harness.Scheduler.Enqueue(Steps.Say("Here is the book."));
        await using var follower = await SseStream.OpenAsync(world.Client(), new HttpRequestMessage(HttpMethod.Get, HarnessRoutes.PersonEvents(Una)));
        await PassAsync(world);
        await follower.UntilAsync(FrameTypes.TurnEnded);

        world.Harness.Scheduler.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task A_check_that_meets_an_ended_grant_suspends_the_wake_and_keeps_it_for_when_the_person_signs_in_again()
    {
        await using var world = new McpWorld();
        await world.ReadyAsync();
        await ScheduleAsync(world, new ScheduleCheck(
            "list_recipes", JsonSerializer.SerializeToElement(new { query = "pan" }), "pancakes", "There are pancakes."));
        world.Harness.Clock.Advance(TimeSpan.FromMinutes(11));
        await FireAsync(world);

        // The grant ended at the provider and the harness has not heard: the check is the first to find out.
        world.Identity.End(Una);
        world.Harness.Clock.Advance(TimeSpan.FromMinutes(10));
        await PassAsync(world);

        var runs = await RunsAsync(world);
        runs.Select(r => r.Outcome).Should().NotContain(ScheduleOutcomes.Failed);
        runs.Last().Outcome.Should().Be(ScheduleOutcomes.Suspended);
        world.Grants.Holds(Una).Should().BeFalse();
        world.Harness.Scheduler.Requests.Should().BeEmpty();
        (await world.Harness.Services.GetRequiredService<LocalHarness>().WorkAsync("sample")).Queued.Should().ContainSingle("the input is kept");

        await world.Grants.StartAsync(Una, world.Server.PersonToken(Una), CancellationToken.None);
        world.Harness.Scheduler.Enqueue(Steps.Say("There are pancakes in the book."));
        await using var follower = await SseStream.OpenAsync(world.Client(), new HttpRequestMessage(HttpMethod.Get, HarnessRoutes.PersonEvents(Una)));
        await PassAsync(world);
        await follower.UntilAsync(FrameTypes.TurnEnded);

        world.Harness.Scheduler.Requests.Should().ContainSingle("the wake that waited has now run");
        (await RunsAsync(world)).Select(r => r.Outcome).Should().NotContain(ScheduleOutcomes.Failed);
    }

    [Fact]
    public async Task A_check_that_meets_a_person_who_lost_the_product_suspends_the_wake_as_well()
    {
        await using var world = new McpWorld();
        await world.ReadyAsync();
        await ScheduleAsync(world, new ScheduleCheck(
            "list_recipes", JsonSerializer.SerializeToElement(new { query = "pan" }), "pancakes", "There are pancakes."));
        world.Harness.Clock.Advance(TimeSpan.FromMinutes(11));
        await FireAsync(world);

        // The product token is refused as not entitled while the harness still holds the person's entitlement cached.
        world.Identity.NotEntitled.Add(Una);
        await PassAsync(world);

        (await RunsAsync(world)).Last().Outcome.Should().Be(ScheduleOutcomes.Suspended);
        (await world.Harness.Services.GetRequiredService<LocalHarness>().WorkAsync("sample")).Queued.Should().ContainSingle();
        world.Grants.Holds(Una).Should().BeTrue("losing one product's action ends no grant");
    }

    [Fact]
    public async Task A_subscription_of_a_person_who_lost_the_product_is_suspended_and_says_so_in_its_conversation()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        world.Harness.Scheduler.Enqueue(Steps.LoadSkill(HarnessSkills.Cron), Steps.Call((EventsSubscribe, """{"event":"recipe.added","arguments":{"cuisine":"french"},"title":"French recipes"}""")), Steps.Say("Done."));
        await using (var stream = await world.Harness.OpenTurnAsync(hash, "m1", "follow it", "c1", agent: "sample"))
        {
            var (asked, before) = await stream.UntilAsync(FrameTypes.PermissionAsked);
            using var client = world.Client();
            await client.PostAsync(
                HarnessRoutes.PermissionReply(Una, before.First().Str("turnId")!, asked.Data.GetProperty("request").GetProperty("requestId").GetString()!),
                JsonContent.Create(new PermissionReplyPost { Reply = PermissionReplies.Once }, AgentContractsJsonContext.Default.PermissionReplyPost));
            await stream.ReadToEndAsync();
        }

        Lapse(world);
        world.Identity.Holds = _ => [];
        await world.Harness.Services.GetRequiredService<TheKrystalShip.Harness.Events.EventBook>()
            .PollDueAsync(world.Harness.Clock.GetUtcNow(), CancellationToken.None);

        (await world.Harness.Services.GetRequiredService<IEventStore>().ListAsync("sample", Una)).Single().Suspended.Should().Contain(NotInstalled);
        (await HistoryAsync(world)).Entries.Single(e => e.Kind == HistoryEntryKinds.Notice).Notice
            .Should().StartWith("The subscription French recipes is suspended").And.Contain(NotInstalled);
    }

    private const string EventsSubscribe = TheKrystalShip.Harness.Events.EventTools.Subscribe;
}
