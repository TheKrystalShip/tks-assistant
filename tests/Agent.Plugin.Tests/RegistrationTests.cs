using System.Net;
using System.Net.Http.Json;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Testing;

namespace TheKrystalShip.Agent.Plugin.Tests;

public class RegistrationTests
{
    [Fact]
    public async Task The_profile_is_read_from_the_directory_and_registered_at_startup()
    {
        await using var fx = await new PluginFixture().StartAsync();
        await fx.WaitForRegistrationAsync();

        var status = await fx.Harness.StatusAsync();
        var profile = status.Profiles.Should().ContainSingle(p => p.Plugin == "notes").Subject;
        profile.Hash.Should().Be(fx.Registration.Hash);
        profile.Tools.Should().Be(4);
        profile.Skills.Should().Be(1);

        fx.Registration.Profile.PromptAppendix.Should().StartWith("You keep a person's notes.");
        fx.Registration.Profile.Tools.Select(t => t.Name).Should().Equal("add_note", "edit_note", "list_notes", "clear_notes");
        fx.Registration.Profile.Tools[0].Class.Should().Be(ToolClasses.Write);
    }

    [Fact]
    public async Task Registration_is_retried_with_a_wait_while_the_harness_is_unreachable()
    {
        await using var fx = new PluginFixture();
        fx.Gate.Open = false;
        await fx.StartAsync();

        await Task.Delay(300);
        fx.Registration.Hash.Should().BeNull();
        fx.Gate.Seen.Count(r => r == "PUT /profiles/notes").Should().BeGreaterThan(2);

        fx.Gate.Open = true;
        await fx.WaitForRegistrationAsync();
        (await fx.Harness.StatusAsync()).Profiles.Should().ContainSingle(p => p.Plugin == "notes");
    }

    [Fact]
    public async Task A_harness_that_forgot_the_profile_is_told_it_again_and_the_turn_goes_through()
    {
        // The watch is off so the turn is what finds the profile missing.
        await using var fx = await new PluginFixture(
            harnessSettings: new Dictionary<string, string?> { ["Harness:MaxProfilesPerPlugin"] = "1" },
            services: s => s.Configure<AssistantPluginOptions>(o => o.RegistrationWatchInterval = TimeSpan.FromHours(1))).StartAsync();
        await fx.WaitForRegistrationAsync();
        var hash = fx.Registration.Hash;
        // The watch checks once as it starts; once the harness has answered that check, the watch sleeps.
        await Eventually.Holds(() => fx.Gate.Answered.Contains("GET /status"), "the watch's first check is answered");

        // Another profile of the same plugin takes the harness's only place, which is what a restart does to this one.
        using (var direct = fx.HarnessClientDirect())
        {
            var other = fx.Registration.Profile with { PromptAppendix = "Something else." };
            (await direct.PutAsync("/profiles/notes", JsonContent.Create(other, AgentContractsJsonContext.Default.PluginProfile)))
                .EnsureSuccessStatusCode();
        }

        fx.Scheduler.Enqueue(Steps.Say("Hello."));
        await using var stream = await fx.TurnAsync(fx.Browser(), "hi");
        var frames = await stream.ReadToEndAsync();

        frames.Last().Event.Should().Be("turn.final");
        frames.Last().Str("text").Should().Be("Hello.");
        fx.Registration.Hash.Should().Be(hash);
        fx.Gate.Seen.Count(r => r == "PUT /profiles/notes").Should().Be(2);
        fx.Gate.Seen.Count(r => r == "POST /turns").Should().Be(2);
    }

    [Fact]
    public async Task A_harness_that_goes_away_and_comes_back_without_the_profile_is_told_it_again_with_no_turn()
    {
        await using var fx = await new PluginFixture(
            harnessSettings: new Dictionary<string, string?> { ["Harness:MaxProfilesPerPlugin"] = "1" }).StartAsync();
        await fx.WaitForRegistrationAsync();
        var hash = fx.Registration.Hash!;

        fx.Gate.Open = false;
        await Task.Delay(150);

        // The profile the harness holds when it returns is not the plugin's, as after a restart it holds none.
        using (var direct = fx.HarnessClientDirect())
        {
            var other = fx.Registration.Profile with { PromptAppendix = "Something else." };
            (await direct.PutAsync("/profiles/notes", JsonContent.Create(other, AgentContractsJsonContext.Default.PluginProfile)))
                .EnsureSuccessStatusCode();
        }

        fx.Gate.Open = true;

        await Eventually.Holds(
            async () => (await fx.Harness.StatusAsync()).Profiles.Any(p => p.Plugin == "notes" && p.Hash == hash),
            "the plugin registers the profile again on its own");

        fx.Gate.Seen.Count(r => r == "POST /turns").Should().Be(0);
    }

    [Fact]
    public async Task A_catalog_entry_without_a_handler_stops_the_plugin_starting_and_names_the_tool()
    {
        await using var fx = new PluginFixture(extraTools: true);

        var start = () => fx.StartAsync();

        var thrown = await start.Should().ThrowAsync<InvalidOperationException>();
        thrown.Which.Message.Should().Contain("explode").And.Contain("slow").And.Contain("import_notes");
    }

    [Fact]
    public async Task A_handler_the_catalog_does_not_list_stops_the_plugin_starting_and_names_the_tool()
    {
        await using var fx = new PluginFixture(services: s => s.AddSingleton<IPluginTool>(
            new TestTool("ghost", (_, _) => ValueTask.FromResult(PluginToolResult.Ok("boo")))));

        var start = () => fx.StartAsync();

        var thrown = await start.Should().ThrowAsync<InvalidOperationException>();
        thrown.Which.Message.Should().Contain("ghost").And.Contain("does not list");
    }

    [Fact]
    public async Task A_harness_that_cannot_be_reached_is_an_unavailable_assistant_to_the_person()
    {
        await using var fx = new PluginFixture();
        await fx.StartAsync();
        await fx.WaitForRegistrationAsync();
        fx.Gate.Open = false;

        using var browser = fx.Browser();
        var response = await browser.GetAsync("/assistant/conversations");

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await response.Content.ReadAsStringAsync()).Should().Contain("assistant-unavailable");
    }
}
