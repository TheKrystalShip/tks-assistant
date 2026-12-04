extern alias Sample;

using System.Net.Http.Json;
using System.Text.Json;

using Microsoft.Extensions.DependencyInjection;

using Sample::TheKrystalShip.Agent.Mcp.Sample;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Assistant;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Harness.Schedules;
using TheKrystalShip.Llm.Models;
using TheKrystalShip.Testing;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// A schedule the model makes with <c>cron_create</c>, checked by a read tool of the agent's own server over MCP, as the
/// person, before it wakes anyone.
/// </summary>
public class McpScheduleTests
{
    private const string Una = "user-1";

    private static async Task MakeAsync(McpWorld world, string hash, string arguments)
    {
        world.Harness.Scheduler.Enqueue(Steps.LoadSkill(HarnessSkills.Cron), Steps.Call((ScheduleTools.Create, arguments)), Steps.Say("Scheduled."));
        await using var stream = await world.OpenTurnAsync(hash);
        await stream.ReadToEndAsync();
    }

    private static async Task<ScheduleInfo> ScheduleAsync(McpWorld world)
    {
        using var client = world.Client();
        return (await client.GetFromJsonAsync(HarnessRoutes.ConversationSchedules(Una, "c1"), AgentContractsJsonContext.Default.ScheduleList))!
            .Schedules.Single();
    }

    private static async Task<int> RunningAsync(McpWorld world)
    {
        using var client = world.Client();
        return (await client.GetFromJsonAsync(HarnessRoutes.PersonTurns(Una), AgentContractsJsonContext.Default.RunningTurns))!.Turns.Count;
    }

    // The schedule comes due and the harness drives its check, as it does on its own interval.
    private static async Task DueAsync(McpWorld world)
    {
        world.Harness.Clock.Advance(TimeSpan.FromMinutes(16));
        await world.Harness.Services.GetRequiredService<ScheduleBook>().FireDueAsync(world.Harness.Clock.GetUtcNow(), CancellationToken.None);
        await world.Harness.Services.GetRequiredService<WorkDriver>().PassAsync(CancellationToken.None);
    }

    private static int Checks(McpWorld world) =>
        world.Tap.Bodies.Count(b => b.Contains("\"tools/call\"") && b.Contains("recipe_count"));

    [Fact]
    public async Task An_if_check_wakes_the_conversation_only_when_the_read_tools_answer_matches()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        await MakeAsync(world, hash,
            """{"title":"Watch the book","prompt":"Tell me what is in the book.","when":"every 15m","if":{"tool":"recipe_count","matches":"holds 2 recipes","says":"The book is down to two recipes."}}""");
        var asked = world.Harness.Scheduler.Requests.Count;

        await DueAsync(world);

        Checks(world).Should().Be(1, "the harness called the read tool over MCP before waking anyone");
        world.Harness.Scheduler.Requests.Count.Should().Be(asked, "the book holds three recipes, which the check does not match");
        (await ScheduleAsync(world)).Runs.Last().Outcome.Should().Be(ScheduleOutcomes.Skipped);

        world.Recipes.Delete("ramen");
        world.Harness.Scheduler.Enqueue(Steps.Say("There are two recipes."));
        await DueAsync(world);
        await world.Harness.Scheduler.WaitForRequestsAsync(asked + 1);

        Checks(world).Should().Be(2);
        var check = world.Tap.Bodies.Last(b => b.Contains("\"tools/call\"") && b.Contains("recipe_count"));
        JsonDocument.Parse(check).RootElement.GetProperty("params").GetProperty("_meta").GetProperty("com.thekrystalship/call")
            .GetProperty("attended").GetBoolean().Should().BeFalse("nobody started the turn the check stands for");
        var schedule = await ScheduleAsync(world);
        schedule.Runs.Select(r => r.Outcome).Should().Contain(ScheduleOutcomes.Woke);
        world.Harness.Scheduler.Requests.Last().Messages.Should().Contain(m => m.Content.Contains("Tell me what is in the book."));
    }

    [Fact]
    public async Task An_until_check_ends_the_schedule_without_waking_once_the_read_tools_answer_matches()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        await MakeAsync(world, hash,
            """{"title":"Until two","prompt":"Tell me what is in the book.","when":"every 15m","until":{"tool":"recipe_count","matches":"holds 2 recipes","says":"The book is down to two recipes."}}""");
        var asked = world.Harness.Scheduler.Requests.Count;
        world.Harness.Scheduler.Enqueue(Steps.Say("Still three."));

        await DueAsync(world);
        await world.Harness.Scheduler.WaitForRequestsAsync(asked + 1);
        await Eventually.Holds(async () => (await RunningAsync(world)) == 0, "the wake's turn has ended");

        (await ScheduleAsync(world)).NextAt.Should().NotBeNull("the check did not match, so the schedule woke the conversation and stands");

        world.Recipes.Delete("ramen");
        asked = world.Harness.Scheduler.Requests.Count;
        await DueAsync(world);

        world.Harness.Scheduler.Requests.Count.Should().Be(asked, "a match ends the schedule without a wake");
        var ended = await ScheduleAsync(world);
        ended.NextAt.Should().BeNull();
        ended.Runs.Last().Should().Match<ScheduleRunInfo>(r => r.Outcome == ScheduleOutcomes.Ended && r.Detail == "The book is down to two recipes.");
    }
}
