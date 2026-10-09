using System.Net;
using System.Net.Http.Json;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tests;

/// <summary>A skill that lists tools brings the deferred ones with it; reference files are found by bare name.</summary>
public class SkillToolsTests
{
    private static ProfileTool Deferred(string name, string description) => new()
    {
        Name = name,
        Description = description,
        Parameters = Profiles.Schema(),
        Deferred = true,
    };

    private static PluginProfile Profile(params string[] allowed) => Profiles.Kgsm(
        Profiles.Tool("get_status"),
        Deferred("restore_backup", "Restores a server from a backup archive."),
        Deferred("list_backups", "Lists the backups a server has.")) with
    {
        Skills =
        [
            new ProfileSkill
            {
                Name = "backup-guide",
                Description = "How backups are taken and restored.",
                Body = "Back up before you restore.",
                AllowedTools = allowed.Length == 0 ? null : allowed,
                References = new Dictionary<string, string> { ["references/restore.md"] = "Restore steps." },
            },
        ],
    };

    [Fact]
    public async Task Loading_a_skill_describes_its_deferred_tools_and_makes_them_callable_without_a_lookup()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile("get_status", "restore_backup"));
        fx.Scheduler.Enqueue(
            Steps.Call(("use_skill", """{"name":"backup-guide"}""")),
            Steps.Call(("restore_backup", """{"name":"terraria"}""")),
            Steps.Say("Restored."));

        await using var stream = await fx.OpenTurnAsync(hash);
        var (called, before) = await stream.UntilAsync("tool.called");
        var turnId = before.First(f => f.Type == "turn.admitted").Str("turnId")!;
        (await fx.PostResultAsync(turnId, called.Str("callId")!, new ToolResultPost { Text = "restored" })).EnsureSuccessStatusCode();
        var all = before.Concat(await stream.ReadToEndAsync()).ToList();

        called.Str("tool").Should().Be("restore_backup");
        var skill = all.First(f => f.Type == "tool.success" && f.Str("tool") == "use_skill").Str("text")!;
        skill.Should().StartWith("<skill_content name=\"backup-guide\">")
            .And.Contain("\n<skill_tools>\n<tool name=\"restore_backup\">")
            .And.Contain("Restores a server from a backup archive.").And.Contain("Parameters (JSON Schema):")
            .And.EndWith("</skill_tools>");
        skill.Should().NotContain("get_status", "a tool already in the catalog is not repeated")
            .And.NotContain("list_backups", "a tool the skill does not list stays out");

        var offered = fx.Scheduler.Requests.Select(r => r.Tools!.Select(t => t.Name).Contains("restore_backup")).ToList();
        offered.Should().Equal(false, true, true);
    }

    [Fact]
    public async Task The_tools_stay_on_offer_in_the_next_turn_and_the_skill_loads_as_a_stub()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile("restore_backup"));
        fx.Scheduler.Enqueue(
            Steps.Call(("use_skill", """{"name":"backup-guide"}""")), Steps.Say("Loaded."),
            Steps.Call(("use_skill", """{"name":"backup-guide"}""")), Steps.Say("Already."));

        await using (var first = await fx.OpenTurnAsync(hash, messageId: "m1", conversation: "c1"))
            await first.ReadToEndAsync();
        await using var second = await fx.OpenTurnAsync(hash, messageId: "m2", conversation: "c1");
        var frames = await second.ReadToEndAsync();

        var requests = fx.Scheduler.Requests.ToArray();
        requests[2].Tools!.Select(t => t.Name).Should().Contain("restore_backup", "the first turn's skill load described it");
        frames.First(f => f.Type == "tool.success").Str("text").Should().Contain("already loaded").And.NotContain("skill_tools");

        // The first turn's result is replayed whole, so the model still reads the description.
        requests[2].Messages.Where(m => m.Role == LlmRole.Tool).Select(m => m.Content)
            .Should().Contain(c => c.Contains("<skill_tools>") && c.Contains("Restores a server"));
    }

    [Fact]
    public async Task A_skill_that_lists_nothing_loads_as_before()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile());
        fx.Scheduler.Enqueue(Steps.Call(("use_skill", """{"name":"backup-guide"}""")), Steps.Say("Loaded."));

        await using var stream = await fx.OpenTurnAsync(hash);
        var frames = await stream.ReadToEndAsync();

        frames.First(f => f.Type == "tool.success").Str("text").Should().NotContain("skill_tools");
        fx.Scheduler.Requests.Last().Tools!.Select(t => t.Name).Should().NotContain("restore_backup");
    }

    [Fact]
    public async Task An_allowed_tool_the_profile_lacks_is_refused_at_registration()
    {
        await using var fx = new HarnessFixture();
        using var client = fx.Client();
        var profile = Profile("restore_backup", "teleport");

        var response = await client.PutAsync(
            HarnessRoutes.Profile(profile.Id), JsonContent.Create(profile, AgentContractsJsonContext.Default.PluginProfile));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var error = await response.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.HarnessError);
        error!.Problems.Should().ContainSingle().Which.Should().Contain("skill 'backup-guide'").And.Contain("'teleport'");
    }

    [Fact]
    public async Task A_reference_file_is_found_by_its_bare_name_and_a_wrong_name_lists_the_files()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile());
        fx.Scheduler.Enqueue(
            Steps.Call(("use_skill", """{"name":"backup-guide","file":"restore.md"}""")),
            Steps.Call(("use_skill", """{"name":"backup-guide","file":"nope.md"}""")),
            Steps.Say("Done."));

        await using var stream = await fx.OpenTurnAsync(hash);
        var frames = await stream.ReadToEndAsync();

        frames.First(f => f.Type == "tool.success").Str("text").Should().Be("Restore steps.");
        frames.Single(f => f.Type == "tool.failed").Str("text").Should().Contain("no reference file 'nope.md'").And.Contain("references/restore.md");
    }
}
