using System.Net.Http.Json;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// Every call is shown with <c>tool.started</c>, the harness's own tools included, carrying its title and
/// class; a plugin's outcome line rides the result, and the history keeps all three.
/// </summary>
public class ToolStartedTests
{
    private static PluginProfile Profile() => Profiles.Kgsm(
        Profiles.Tool("get_status") with { Title = "Status of {name}" }) with
    {
        Skills =
        [
            new ProfileSkill { Name = "backup-guide", Description = "How backups are taken.", Body = "Back up first." },
        ],
    };

    [Fact]
    public async Task A_skill_the_harness_loads_itself_is_shown_with_its_title_and_never_sent_to_the_plugin()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile());
        fx.Scheduler.Enqueue(Steps.Call(("skill", """{"name":"backup-guide"}""")), Steps.Say("Loaded."));

        await using var stream = await fx.OpenTurnAsync(hash);
        var frames = await stream.EndedAsync();

        var started = frames.Calls.Single();
        started.Tool.Should().Be("skill");
        started.Title.Should().Be("Skill backup-guide");
        started.Class.Should().Be(ToolClasses.Read);
        frames.Updates.Where(u => u.SessionUpdate == "tool_call_update").Select(u => u.Status).Should().Equal("in_progress", "completed");
        stream.Handed.Should().BeEmpty();
    }

    [Fact]
    public async Task A_plugin_tool_is_shown_before_it_is_called_and_its_outcome_reaches_the_history()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile());
        fx.Scheduler.Enqueue(Steps.Call(("get_status", """{"name":"terraria"}""")), Steps.Say("Terraria is up."));

        await using (var stream = await fx.OpenTurnAsync(hash))
        {
            var called = await stream.CalledAsync();
            var started = (await stream.UntilAsync(t => t.Calls.Count > 0)).Calls.Single();
            started.Id.Should().Be(called.CallId);
            started.Title.Should().Be("Status of terraria");

            await fx.PostResultAsync(
                stream.Id, called.CallId,
                new ToolResultPost { Text = "running, 2 players", Outcome = "running, 2 online" });
            var rest = await stream.EndedAsync();
            rest.Done().Single().Outcome.Should().Be("running, 2 online");
        }

        using var client = fx.Client();
        var history = await client.GetFromJsonAsync(
            HarnessRoutes.Conversation("user-1", "c1"), AgentContractsJsonContext.Default.ConversationHistory);
        var tool = history!.Entries.Single().Turn!.Tools.Single();
        tool.Title.Should().Be("Status of terraria");
        tool.Class.Should().Be(ToolClasses.Read);
        tool.Outcome.Should().Be("running, 2 online");
    }

    [Fact]
    public async Task A_title_that_names_no_argument_of_its_tool_is_refused_at_registration()
    {
        await using var fx = new HarnessFixture();
        var profile = Profiles.Kgsm(Profiles.Tool("get_status") with { Title = "Status of {server}" });

        var refused = (await fx.Services.GetRequiredService<LocalHarness>().RegisterProfileAsync(profile.Id, profile, CancellationToken.None)).Refusal;

        refused!.Problems.Should().ContainMatch("*the title names 'server'*");
    }
}
