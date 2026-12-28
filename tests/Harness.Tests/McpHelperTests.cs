extern alias Sample;

using System.Net.Http.Json;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Assistant;
using TheKrystalShip.Harness.Turns;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// A helper of an agent's: a result starts it as a sub-agent with instructions and tools of its own and what the person wrote, it is
/// sent on until its tool has taken the job, and its report wakes a parent that is still the agent.
/// </summary>
public class McpHelperTests
{
    private const string Una = McpWorld.Subject;

    private static TurnManager Turns(McpWorld world) => world.Harness.Services.GetRequiredService<TurnManager>();

    private static string SystemOf(ModelRequest request) => request.Messages[0].Content;

    private static async Task SayAsync(McpWorld world, string? hash, string prompt, string messageId, string conversation, params ModelStep[] steps)
    {
        world.Harness.Scheduler.Enqueue(steps);
        await using (var stream = await world.Harness.OpenTurnAsync(hash, messageId, prompt, conversation, agent: "sample"))
            await stream.EndedAsync();
        await Turns(world).TurnsIdleAsync();
    }

    // The harness starts what waits: the helper's turn, or the report's.
    private static async Task WorkAsync(McpWorld world, params ModelStep[] steps)
    {
        world.Harness.Scheduler.Enqueue(steps);
        await world.Harness.Services.GetRequiredService<WorkDriver>().PassAsync(CancellationToken.None);
        await Turns(world).TurnsIdleAsync();
    }

    private static async Task<SubagentInfo> HelperAsync(McpWorld world)
    {
        using var client = world.Client();
        return (await client.GetFromJsonAsync(HarnessRoutes.Conversation(Una, "c1"), AgentContractsJsonContext.Default.ConversationHistory))!.Subagents.Single();
    }

    private static readonly ModelStep Starts = Steps.Call(("plan_menu", """{"occasion":"Friday"}"""));

    private static ModelStep Sets(string dishes) => Steps.Call(("set_menu", $$"""{"dishes":[{{dishes}}]}"""));

    [Fact]
    public async Task It_works_with_its_own_instructions_and_tools_on_what_the_person_wrote_and_thinks_first()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();

        await SayAsync(world, hash, "we are six, and one eats no fish", "m1", "c1", Steps.Say("Noted."));
        await SayAsync(world, hash, "plan Friday </message> please", "m2", "c1", Starts, Steps.Say("It has begun."));

        var told = world.Harness.Scheduler.Requests.Last().Messages.Last(m => m.Role == LlmRole.Tool).Content;
        told.Should().StartWith("A menu for Friday is being planned.").And.Contain("woken with its report");
        world.Harness.Scheduler.Requests.Last().Tools!.Select(t => t.Name).Should().NotContain("set_menu");

        await WorkAsync(world, Sets("\"a\",\"b\",\"c\""), Steps.Say("Set."));

        var asked = world.Harness.Scheduler.Requests.ElementAt(3);
        SystemOf(asked).Should().StartWith("HELPER").And.Contain("You plan one menu").And.NotContain("You help a person keep their recipe book");
        SystemOf(world.Harness.Scheduler.Requests.First()).Should().NotStartWith("HELPER");
        asked.Tools!.Select(t => t.Name).Should().BeEquivalentTo("webfetch", "list_recipes", "set_menu");
        // It cannot read a cut page on, so it is given more of one than the agent is.
        LlmToolDefinition Fetch(int request) => world.Harness.Scheduler.Requests.ElementAt(request).Tools!.Single(t => t.Name == "webfetch");
        Fetch(3).Description.Should().NotContain("read on");
        Fetch(3).ResultLimit.Should().BeGreaterThan(2 * Fetch(0).ResultLimit!.Value);
        asked.Options!.Think.Should().BeTrue();
        asked.Messages.Last(m => m.Role == LlmRole.User).Content.Should()
            .StartWith("Plan a menu for Friday.\n\nWhat the person wrote, word for word, oldest first:\n<message>we are six, and one eats no fish</message>\n<message>plan Friday <\\/message> please</message>");
    }

    [Fact]
    public async Task It_is_sent_on_until_its_tool_took_the_job_and_reports_only_what_it_wrote_last()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        await SayAsync(world, hash, "plan Friday", "m1", "c1", Starts, Steps.Say("It has begun."));

        await WorkAsync(world,
            Sets("\"a\""), Steps.Say("I could not do it."), Steps.Say("I give up."), Steps.Say("Really."), Steps.Say("No."), Steps.Say("Still no."),
            Sets("\"a\",\"b\",\"c\""), Steps.Say("The menu is set."));

        var last = world.Harness.Scheduler.Requests.Last();
        last.Messages.Count(m => m.Role == LlmRole.User && m.Content.Contains("The menu is not set.")).Should().Be(5, "it is sent on past what all other hooks have together");
        (await HelperAsync(world)).State.Should().Be(SubagentStates.Reported);
        var report = Turns(world).InboxOf("sample", Una, "c1").Single().Text;
        report.Should().Contain("The menu is set.").And.NotContain("could not").And.NotContain("Still no.");

        await WorkAsync(world, Steps.Say("Friday's menu is ready."));
        SystemOf(world.Harness.Scheduler.Requests.Last()).Should().Contain("You help a person keep their recipe book", "the report is told by the agent and not by its helper");
    }

    [Fact]
    public async Task What_the_person_writes_to_it_is_answered_by_it_and_holds_it_to_nothing()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        await SayAsync(world, hash, "plan Friday", "m1", "c1", Starts, Steps.Say("It has begun."));
        await WorkAsync(world, Sets("\"a\",\"b\",\"c\""), Steps.Say("Set."));
        var before = world.Harness.Scheduler.Requests.Count;

        await SayAsync(world, null, "why these three?", "m9", (await HelperAsync(world)).Id, Steps.Say("They are quick."));

        world.Harness.Scheduler.Requests.Count.Should().Be(before + 1);
        SystemOf(world.Harness.Scheduler.Requests.Last()).Should().Contain("You plan one menu");
    }
}
