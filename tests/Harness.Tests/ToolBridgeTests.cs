using System.Net.Http.Json;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Agent.Replies;
using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Llm.Agent;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// Past the window's share, a profile's deferred tools are left out of every request and called through tool_call: the
/// host sees the tool's own call, and the model reads back the call it wrote.
/// </summary>
public class ToolBridgeTests
{
    // Any deferred tool exceeds a share of nothing, so the profile's deferred tools are bridged.
    private static HarnessFixture Bridged() =>
        new(new Dictionary<string, string?> { ["Llm:Tools:DeclareDeferredShare"] = "0" });

    private static ProfileTool Deferred(string name, string toolClass, string schema) => new()
    {
        Name = name,
        Description = $"The {name} tool.",
        Parameters = System.Text.Json.JsonDocument.Parse(schema).RootElement.Clone(),
        Class = toolClass,
        Deferred = true,
    };

    private const string NameSchema = """{"type":"object","properties":{"name":{"type":"string"}},"required":["name"]}""";

    private const string TwoSchema =
        """{"type":"object","properties":{"name":{"type":"string"},"archive":{"type":"string"}},"required":["name","archive"]}""";

    private static PluginProfile Profile() => Profiles.Kgsm(
        Profiles.Tool("get_status"),
        Deferred("restore_backup", ToolClasses.Write, TwoSchema),
        Deferred("list_backups", ToolClasses.Read, NameSchema)) with
    {
        Skills =
        [
            new ProfileSkill
            {
                Name = "backup-guide",
                Description = "How backups are taken and restored.",
                Body = "Back up before you restore.",
                AllowedTools = ["restore_backup", "list_backups"],
            },
        ],
    };

    private static string Bridge(string name, string arguments) =>
        System.Text.Json.JsonSerializer.Serialize(
            new Dictionary<string, string> { ["name"] = name, ["arguments"] = arguments },
            BridgeTestJson.Default.DictionaryStringString);

    private static async Task<(HostCall Called, AcpToldTurn All)> AnsweredAsync(HarnessFixture fx, Turn stream, string text)
    {
        var called = await stream.CalledAsync();
        stream.Answer(called, text).Should().BeNull();
        return (called, await stream.EndedAsync());
    }

    [Fact]
    public async Task A_tool_called_through_the_bridge_reaches_the_host_as_its_own_call_and_the_model_reads_the_bridge_call()
    {
        await using var fx = Bridged();
        var hash = await fx.RegisterAsync(Profile());
        fx.Scheduler.Enqueue(
            Steps.Call(("skill", """{"name":"backup-guide"}""")),
            Steps.Call(("tool_call", Bridge("restore_backup", """{"name":"terraria","archive":"monday"}"""))),
            Steps.Say("Restoring."));

        await using var stream = await fx.OpenTurnAsync(hash);
        var (called, all) = await AnsweredAsync(fx, stream, "restored");

        called.Tool.Should().Be("restore_backup");
        called.Arguments!.Value.GetProperty("name").GetString().Should().Be("terraria");
        called.Arguments!.Value.GetProperty("archive").GetString().Should().Be("monday");
        all.Calls.Select(c => c.Tool).Should().Equal("skill", "restore_backup");
        all.Done().Single(f => f.Tool == "restore_backup").Text.Should().Be("restored");

        var requests = fx.Scheduler.Requests.ToArray();
        var declared = requests[0].Tools!.Select(t => t.Name).ToList();
        declared.Should().Contain("tool_call").And.NotContain(["restore_backup", "list_backups"]);
        requests.Should().AllSatisfy(r => r.Tools!.Select(t => t.Name).Should().Equal(declared));

        // What the model reads back is the call it wrote, with the result under the bridge's name.
        var last = requests[^1].Messages;
        last.Should().Contain(m => m.ToolCalls != null && m.ToolCalls.Any(c => c.Name.Name == "tool_call"))
            .And.NotContain(m => m.ToolCalls != null && m.ToolCalls.Any(c => c.Name.Name == "restore_backup"));
        last.Should().Contain(m => m.Role == LlmRole.Tool && m.ToolName!.Name == "tool_call" && m.Content == "restored");

        // The record holds the tool's own call.
        var history = await fx.Services.GetRequiredService<IConversationStore>()
            .GetHistoryAsync("kgsm", ConversationKeys.Of("user-1", "c1"));
        history.Select(e => e.Turn).OfType<ConversationTurnRecord>().Single().Tools.Select(t => t.Name.Name)
            .Should().Equal("skill", "restore_backup");
    }

    [Fact]
    public async Task The_next_turn_replays_the_bridge_call_as_written_and_the_tool_stays_callable()
    {
        await using var fx = Bridged();
        var hash = await fx.RegisterAsync(Profile());
        fx.Scheduler.Enqueue(
            Steps.Call(("skill", """{"name":"backup-guide"}""")),
            Steps.Call(("tool_call", Bridge("list_backups", """{"name":"terraria"}"""))),
            Steps.Say("Two backups."),
            Steps.Call(("tool_call", Bridge("list_backups", """{"name":"valheim"}"""))),
            Steps.Say("One backup."));

        await using (var first = await fx.OpenTurnAsync(hash, messageId: "m1"))
            await AnsweredAsync(fx, first, "monday, tuesday");
        var firstRequests = fx.Scheduler.Requests.Count;
        await using var second = await fx.OpenTurnAsync(hash, messageId: "m2");
        var (called, _) = await AnsweredAsync(fx, second, "monday");

        called.Tool.Should().Be("list_backups");
        var requests = fx.Scheduler.Requests.ToArray();
        var lastOfFirst = requests[firstRequests - 1].Messages;
        var replayed = requests[firstRequests].Messages;
        replayed.Take(lastOfFirst.Count - 1).Select(m => (m.Role, m.Content, Calls: string.Join(",", m.ToolCalls?.Select(c => c.Name.Name + c.Arguments.GetRawText()) ?? [])))
            .Should().Equal(lastOfFirst.Take(lastOfFirst.Count - 1).Select(m => (m.Role, m.Content, Calls: string.Join(",", m.ToolCalls?.Select(c => c.Name.Name + c.Arguments.GetRawText()) ?? []))),
                "the first turn replays as the model read it");
        requests.Should().AllSatisfy(r => r.Tools!.Select(t => t.Name).Should().Equal(requests[0].Tools!.Select(t => t.Name)));
    }

    [Fact]
    public async Task Use_skill_lists_its_deferred_tools_whole_and_says_how_to_call_them()
    {
        await using var fx = Bridged();
        var hash = await fx.RegisterAsync(Profile());
        fx.Scheduler.Enqueue(Steps.Call(("skill", """{"name":"backup-guide"}""")), Steps.Say("Loaded."));

        await using var stream = await fx.OpenTurnAsync(hash);
        var frames = await stream.EndedAsync();

        var text = frames.Done().Single().Text;
        text.Should().Contain("<tool name=\"restore_backup\">\nThe restore_backup tool.\n\nParameters (JSON Schema):\n")
            .And.Contain("\"archive\"")
            .And.Contain("<tool name=\"list_backups\">")
            .And.Contain(ToolBridge.HowToCall);
    }

    [Fact]
    public async Task A_skill_loaded_again_answers_with_its_tools_and_how_to_call_them()
    {
        await using var fx = Bridged();
        var hash = await fx.RegisterAsync(Profile());
        fx.Scheduler.Enqueue(
            Steps.Call(("skill", """{"name":"backup-guide"}""")),
            Steps.Call(("skill", """{"name":"backup-guide"}""")),
            Steps.Say("Loaded."));

        await using var stream = await fx.OpenTurnAsync(hash);
        var frames = await stream.EndedAsync();

        var again = frames.Done().Select(f => f.Text).Last();
        again.Should().StartWith("Skill 'backup-guide' is already loaded above")
            .And.Contain("<tool name=\"restore_backup\">")
            .And.Contain("\"archive\"")
            .And.Contain("<tool name=\"list_backups\">")
            .And.Contain(ToolBridge.HowToCall);
    }

    [Fact]
    public async Task A_bridge_call_the_person_allows_runs_and_is_recorded_as_allowed()
    {
        await using var fx = Bridged();
        var hash = await fx.RegisterAsync(Profile());
        fx.Scheduler.Enqueue(
            Steps.Call(("skill", """{"name":"backup-guide"}""")),
            Steps.Call(("tool_call", Bridge("restore_backup", """{"name":"terraria","archive":"monday"}"""))),
            Steps.Say("Terraria is restored from monday."));

        await using var stream = await fx.OpenTurnAsync(hash);
        var called = await stream.CalledAsync();
        var turnId = stream.Id;
        var callId = called.CallId;
        var asked = await fx.AskAsync(turnId, callId, new PermissionAskPost { Patterns = ["terraria"], Title = "Restore terraria" });
        var decision = (await asked.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.PermissionDecision))!;
        decision.Effect.Should().Be(PermissionActions.Ask);
            await fx.AnswerAskAsync(turnId, decision.RequestId, PermissionReplies.Once);
        (await fx.PostResultAsync(turnId, callId, new ToolResultPost { Text = "restored" })).EnsureSuccessStatusCode();
        var frames = await stream.EndedAsync();

        var ended = frames.Done().Single(c => c.Tool == "restore_backup");
        ended.Text.Should().Be("restored");
        frames.Reply.Should().Be("Terraria is restored from monday.");
        using var reader = fx.Client();
        var history = (await reader.GetFromJsonAsync(HarnessRoutes.Conversation("user-1", "c1"), AgentContractsJsonContext.Default.ConversationHistory))!;
        var restore = history.Entries.Single().Turn!.Tools.Single(t => t.Tool == "restore_backup");
        restore.IsError.Should().BeFalse();
        restore.Permission!.Reply.Should().Be(PermissionReplies.Once);
    }

    [Fact]
    public async Task Declared_within_the_share_the_deferred_tools_are_in_every_request_and_no_bridge_is_offered()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile());
        fx.Scheduler.Enqueue(Steps.Say("Hi."));

        await using var stream = await fx.OpenTurnAsync(hash);
        await stream.EndedAsync();

        fx.Scheduler.Requests.Single().Tools!.Select(t => t.Name).Should()
            .Contain(["restore_backup", "list_backups"]).And.NotContain("tool_call");
    }

    [Fact]
    public async Task A_tool_with_one_parameter_takes_its_bare_value()
    {
        await using var fx = Bridged();
        var hash = await fx.RegisterAsync(Profile());
        fx.Scheduler.Enqueue(
            Steps.Call(("skill", """{"name":"backup-guide"}""")),
            Steps.Call(("tool_call", Bridge("list_backups", "terraria"))),
            Steps.Say("Listed."));

        await using var stream = await fx.OpenTurnAsync(hash);
        var (called, _) = await AnsweredAsync(fx, stream, "monday");

        called.Tool.Should().Be("list_backups");
        called.Arguments!.Value.GetProperty("name").GetString().Should().Be("terraria");
    }

    [Fact]
    public async Task A_change_no_loaded_skill_brought_in_is_held_back_with_its_skill()
    {
        await using var fx = Bridged();
        var hash = await fx.RegisterAsync(Profile());
        fx.Scheduler.Enqueue(Steps.Call(("tool_call", Bridge("restore_backup", """{"name":"terraria","archive":"monday"}"""))), Steps.Say("I will."));

        await using var stream = await fx.OpenTurnAsync(hash);
        var frames = await stream.EndedAsync();

        stream.Handed.Should().BeEmpty();
        var failed = frames.Failed().Single();
        failed.Tool.Should().Be("restore_backup");
        failed.Text.Should().Contain("backup-guide skill").And.Contain("skill").And.Contain("with tool_call");
    }

    [Fact]
    public async Task A_skill_named_as_the_tool_is_answered_with_its_tools()
    {
        await using var fx = Bridged();
        var hash = await fx.RegisterAsync(Profile());
        fx.Scheduler.Enqueue(
            Steps.Call(("skill", """{"name":"backup-guide"}""")),
            Steps.Call(("tool_call", Bridge("backup-guide", """{"name":"terraria"}"""))),
            Steps.Say("Sorry."));

        await using var stream = await fx.OpenTurnAsync(hash);
        var frames = await stream.EndedAsync();

        stream.Handed.Should().BeEmpty();
        var text = frames.Failed().Single().Text;
        text.Should().Contain("backup-guide is a skill, not a tool")
            .And.Contain("<tool name=\"restore_backup\">").And.Contain("<tool name=\"list_backups\">")
            .And.Contain(ToolBridge.HowToCall)
            .And.NotContain("Load it", "the skill is loaded");
    }

    [Theory]
    [InlineData("backup-guide")]
    [InlineData("tool_call")]
    [InlineData("list_backups")]
    public async Task A_call_nested_in_the_arguments_runs_as_the_inner_call(string outer)
    {
        await using var fx = Bridged();
        var hash = await fx.RegisterAsync(Profile());
        fx.Scheduler.Enqueue(
            Steps.Call(("skill", """{"name":"backup-guide"}""")),
            Steps.Call(("tool_call", Bridge(outer, Bridge("restore_backup", """{"name":"terraria","archive":"monday"}""")))),
            Steps.Say("Restoring."));

        await using var stream = await fx.OpenTurnAsync(hash);
        var (called, _) = await AnsweredAsync(fx, stream, "restored");

        called.Tool.Should().Be("restore_backup");
        called.Arguments!.Value.GetProperty("archive").GetString().Should().Be("monday");
    }

    [Fact]
    public async Task Arguments_that_cannot_be_read_are_answered_as_an_unreadable_call()
    {
        await using var fx = Bridged();
        var hash = await fx.RegisterAsync(Profile());
        fx.Scheduler.Enqueue(
            Steps.Call(("skill", """{"name":"backup-guide"}""")),
            Steps.Call(("tool_call", Bridge("restore_backup", """{"name":"terraria", archive}"""))),
            Steps.Say("Sorry."));

        await using var stream = await fx.OpenTurnAsync(hash);
        var frames = await stream.EndedAsync();

        stream.Handed.Should().BeEmpty();
        var failed = frames.Failed().Single();
        failed.Tool.Should().Be("restore_backup");
        failed.Text.Should().Contain("'restore_backup' tool was not run because its arguments could not be read");
    }

    [Fact]
    public async Task A_change_claimed_after_a_bridge_call_that_never_ran_is_held_to_the_unmade_change_check()
    {
        await using var fx = Bridged();
        var hash = await fx.RegisterAsync(Profile());
        fx.Scheduler.Enqueue(
            Steps.Call(("skill", """{"name":"backup-guide"}""")),
            Steps.Call(("tool_call", Bridge("backup-guide", """{"name":"terraria","archive":"monday"}"""))),
            Steps.Say("I've restored terraria from monday."),
            Steps.Say("Terraria has been restored."));

        await using var stream = await fx.OpenTurnAsync(hash);
        var frames = await stream.EndedAsync();

        frames.Reply.Should().EndWith(UnmadeChangeClaim.Correction);
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(Dictionary<string, string>))]
internal sealed partial class BridgeTestJson : System.Text.Json.Serialization.JsonSerializerContext;
