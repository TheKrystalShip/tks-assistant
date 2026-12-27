using System.Net.Http.Json;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Harness.Subagents;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// The mode of a conversation: each change asked about, the files changed at once, or nothing changed at all, whatever the
/// conversation allowed before, for the conversation and its sub-agents, from the next thing the assistant does.
/// </summary>
public class ModeTests
{
    private const string Edit = """{"path":"/notebook/pancakes.md","old_string":"eggs 2","new_string":"eggs 3"}""";

    // The sample agent, which has files and tools that change something, with every mode.
    private static async Task<string> WithModesAsync(McpWorld world, params string[] modes)
    {
        var hash = await world.ReadyAsync();
        var registry = world.Harness.Services.GetRequiredService<ProfileRegistry>();
        var offered = registry.Register("sample", registry.Given("sample")! with { Modes = modes.Length > 0 ? modes : [.. ConversationModes.All] });
        offered.Problems.Should().BeEmpty();
        offered.Profile!.Hash.Should().Be(hash, "the model reads nothing of the modes before the conversation");
        return hash;
    }

    private static async Task SetAsync(McpWorld world, string mode, string conversation = "c1")
    {
        var set = await world.Harness.Core.SetModeAsync("sample", McpWorld.Subject, conversation, mode, CancellationToken.None);
        set.Refusal.Should().BeNull();
        set.Value!.Mode.Should().Be(mode);
    }

    private static async Task<IReadOnlyList<Frame>> TurnAsync(McpWorld world, string hash, string message, params ModelStep[] steps)
    {
        world.Harness.Scheduler.Enqueue(steps);
        await using var stream = await world.OpenTurnAsync(hash, message);
        return await stream.ReadToEndAsync();
    }

    private static string Eggs(McpWorld world) => world.Recipes.Notebook()["pancakes.md"].Text.Split('\n')[3];

    // What the model read with the person's latest message.
    private static string Beside(McpWorld world) => world.Harness.Scheduler.Requests.Last().Messages.Last(m => m.Role == LlmRole.User).Content;

    [Fact]
    public async Task Plan_only_refuses_every_change_and_asks_nobody_whatever_the_conversation_allows()
    {
        await using var world = new McpWorld();
        var hash = await WithModesAsync(world);
        await world.Harness.AllowAsync(McpWorld.Subject, "c1", ConversationRules.EveryAsk, agent: "sample");
        await SetAsync(world, ConversationModes.Plan);

        var frames = await TurnAsync(world, hash, "m1",
            Steps.Call(("edit", Edit)), Steps.Call(("delete_recipe", """{"id":"ramen"}""")), Steps.Call(("rename_recipe", """{"id":"ramen","name":"X"}""")),
            Steps.Call(("read", """{"path":"/notebook/pancakes.md"}""")), Steps.Say("I would put three eggs in."));

        frames.Should().NotContain(f => f.Type == FrameTypes.PermissionAsked).And.NotContain(f => f.Type == FrameTypes.ToolConfirmation);
        frames.Count(f => f.Type == FrameTypes.ToolFailed).Should().Be(3);
        frames.Count(f => f.Type == FrameTypes.ToolSuccess).Should().Be(1, "reading goes on");
        Eggs(world).Should().Be("eggs 2");
        world.Tap.Bodies.Should().NotContain(b => b.Contains("\"tools/call\"") && (b.Contains("delete_recipe") || b.Contains("rename_recipe") || b.Contains("files_write")));
        world.Harness.Scheduler.Requests.Last().Messages.First(m => m.Role == LlmRole.Tool).Content.Should()
            .Contain("Plan only is on in this conversation, so edit was not run and nothing was changed.");
    }

    [Fact]
    public async Task The_model_is_told_of_plan_only_with_every_message_and_once_that_it_ended()
    {
        await using var world = new McpWorld();
        var hash = await WithModesAsync(world);

        await TurnAsync(world, hash, "m1", Steps.Say("Hello."));
        Beside(world).Should().NotContain("Plan only");
        await SetAsync(world, ConversationModes.Plan);
        foreach (var message in new[] { "m2", "m3" })
        {
            await TurnAsync(world, hash, message, Steps.Say("The plan."));
            Beside(world).Should().Contain("Plan only is on: the person wants a plan now");
        }

        await SetAsync(world, ConversationModes.Ask);
        await TurnAsync(world, hash, "m4", Steps.Say("Doing it."));
        Beside(world).Should().Contain("Plan only is off now: files can be changed again.");
        await TurnAsync(world, hash, "m5", Steps.Say("Done."));
        Beside(world).Should().NotContain("Plan only");
    }

    [Fact]
    public async Task A_list_written_as_the_plan_does_not_send_the_assistant_back_to_work()
    {
        await using var world = new McpWorld();
        var hash = await WithModesAsync(world);
        await SetAsync(world, ConversationModes.Plan);

        var frames = await TurnAsync(world, hash, "m1",
            Steps.Call(("todowrite", """{"todos":[{"content":"Change the eggs","status":"pending","priority":"high"}]}""")), Steps.Say("That is the plan."));

        frames.Single(f => f.Type == FrameTypes.TurnFinal).Str("text").Should().Be("That is the plan.");
        world.Harness.Scheduler.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task Accept_edits_changes_files_at_once_and_still_asks_about_everything_else()
    {
        await using var world = new McpWorld();
        var hash = await WithModesAsync(world);
        await SetAsync(world, ConversationModes.Edits);
        world.Harness.Scheduler.Enqueue(Steps.Call(("edit", Edit)), Steps.Call(("delete_recipe", """{"id":"ramen"}""")), Steps.Say("Done."));

        await using var stream = await world.OpenTurnAsync(hash);
        var (asked, _) = await stream.UntilAsync(FrameTypes.PermissionAsked);

        asked.Data.GetProperty("request").GetProperty("permission").GetString().Should().Be("delete_recipe");
        Eggs(world).Should().Be("eggs 3");
    }

    [Fact]
    public async Task An_edit_that_waits_goes_on_when_the_person_accepts_edits()
    {
        await using var world = new McpWorld();
        var hash = await WithModesAsync(world);
        world.Harness.Scheduler.Enqueue(Steps.Call(("edit", Edit)), Steps.Say("Three eggs."));

        await using var stream = await world.OpenTurnAsync(hash);
        await stream.UntilAsync(FrameTypes.PermissionAsked);
        await SetAsync(world, ConversationModes.Edits);
        await stream.ReadToEndAsync();

        Eggs(world).Should().Be("eggs 3");
    }

    [Fact]
    public async Task The_mode_alone_decides_what_becomes_of_the_files()
    {
        await using var world = new McpWorld();
        await world.ReadyAsync();
        await world.Harness.AllowAsync(McpWorld.Subject, "c1", "edit", agent: "sample");
        var hash = await WithModesAsync(world);

        var offered = await world.Harness.Core.ListConversationRulesAsync("sample", McpWorld.Subject, "c1", CancellationToken.None);
        offered.Rules.Select(r => r.Permission).Should().NotContain(["write", "edit"]).And.Contain("delete_recipe");
        world.Harness.Scheduler.Enqueue(Steps.Call(("edit", Edit)), Steps.Say("Asked."));
        await using var stream = await world.OpenTurnAsync(hash);
        await stream.UntilAsync(FrameTypes.PermissionAsked);
        Eggs(world).Should().Be("eggs 2");
    }

    [Fact]
    public async Task Plan_only_asks_about_every_command_once_and_offers_no_always()
    {
        var folder = Directory.CreateTempSubdirectory("mode-tests-").FullName;
        await using var world = new McpWorld(settings: new Dictionary<string, string?>
        {
            ["Harness:Shell:Enabled"] = "true", ["Harness:Shell:Ask"] = "none", ["Harness:Shell:Directory"] = folder,
        });
        var hash = await WithModesAsync(world);
        await world.Harness.AllowAsync(McpWorld.Subject, "c1", ConversationRules.EveryAsk, agent: "sample");
        await SetAsync(world, ConversationModes.Plan);
        world.Harness.Scheduler.Enqueue(Steps.Call(("shell", """{"command":"echo made > a.txt"}""")), Steps.Say("Asked."));

        await using var stream = await world.OpenTurnAsync(hash);
        var (asked, before) = await stream.UntilAsync(FrameTypes.PermissionAsked);
        var request = asked.Data.GetProperty("request");
        request.GetProperty("summary").GetString().Should().Be("echo made > a.txt");
        request.GetProperty("always").GetArrayLength().Should().Be(0);
        File.Exists(Path.Combine(folder, "a.txt")).Should().BeFalse();

        using var client = world.Client();
        await client.PostAsJsonAsync(
            HarnessRoutes.PermissionReply(McpWorld.Subject, before[0].Str("turnId")!, request.GetProperty("requestId").GetString()!),
            new PermissionReplyPost { Reply = PermissionReplies.Once }, AgentContractsJsonContext.Default.PermissionReplyPost);
        await stream.ReadToEndAsync();
        File.Exists(Path.Combine(folder, "a.txt")).Should().BeTrue("what the person lets run, runs");
    }

    [Fact]
    public async Task A_sub_agent_is_in_its_parents_mode_as_it_changes()
    {
        await using var world = new McpWorld();
        var hash = await WithModesAsync(world);
        var frames = await TurnAsync(world, hash, "m1",
            Steps.Call((SubagentTools.Name, """{"description":"Eggs","prompt":"Count the eggs"}""")), Steps.Say("Started."));
        var child = frames.Single(f => f.Type == FrameTypes.ToolSuccess).Data.GetProperty("card").GetProperty("id").GetString()!;
        async Task<string?> ModeAsync(string id) =>
            (await world.Harness.Core.ReadSettingsAsync("sample", McpWorld.Subject, id, CancellationToken.None)).Mode;

        (await ModeAsync(child)).Should().Be(ConversationModes.Ask);
        await SetAsync(world, ConversationModes.Plan);
        (await ModeAsync(child)).Should().Be(ConversationModes.Plan);
        await SetAsync(world, ConversationModes.Edits, child);
        (await ModeAsync("c1")).Should().Be(ConversationModes.Edits);
        (await ModeAsync("c2")).Should().Be(ConversationModes.Ask, "another conversation has its own");
    }

    [Fact]
    public async Task An_agent_that_names_no_mode_has_none_and_one_the_harness_does_not_know_is_left_out()
    {
        await using var world = new McpWorld();
        await world.ReadyAsync();
        var none = await world.Harness.Core.ReadSettingsAsync("sample", McpWorld.Subject, "c1", CancellationToken.None);
        (none.Mode, none.Modes.Count).Should().Be((null, 0));
        (await world.Harness.Core.SetModeAsync("sample", McpWorld.Subject, "c1", ConversationModes.Plan, CancellationToken.None)).Refusal.Should().NotBeNull();

        await WithModesAsync(world, "reckless", ConversationModes.Plan);
        var one = await world.Harness.Core.ReadSettingsAsync("sample", McpWorld.Subject, "c1", CancellationToken.None);
        one.Modes.Should().Equal(new ConversationModeChoice(ConversationModes.Plan, "Plan only"));
        one.Mode.Should().Be(ConversationModes.Plan, "a conversation begins in the first");
    }
}
