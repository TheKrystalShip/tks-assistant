using System.Net;
using System.Net.Http.Json;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Llm.Conversation;

namespace TheKrystalShip.Harness.Tests;

/// <summary>The operators' tool switches: what each agent's model is offered, changed while the harness runs.</summary>
public sealed class ToolSwitchTests
{
    private static readonly AgentContractsJsonContext Json = AgentContractsJsonContext.Default;

    private static PluginProfile Agent() =>
        Profiles.Kgsm(Profiles.Tool("get_status"), Profiles.Tool("restart_server", ToolClasses.Write)) with
        {
            Skills =
            [
                new ProfileSkill { Name = "restarts", Description = "Restarting a server.", Body = "Restart it.", AllowedTools = ["get_status", "restart_server"] },
            ],
        };

    private static async Task<ToolSwitchList> ListAsync(HttpClient client)
    {
        var answer = await client.GetAsync(HarnessRoutes.ToolSwitches);
        answer.EnsureSuccessStatusCode();
        return (await answer.Content.ReadFromJsonAsync(Json.ToolSwitchList))!;
    }

    private static Task<HttpResponseMessage> SwitchAsync(HttpClient client, string tool, bool on) =>
        client.PutAsJsonAsync(HarnessRoutes.ToolSwitchOf(tool), new ToolSwitchSet { On = on }, Json.ToolSwitchSet);

    private static RegisteredProfile Current(HarnessFixture fx) => fx.Services.GetRequiredService<ProfileRegistry>().Current("kgsm")!;

    [Fact]
    public async Task The_list_names_every_tool_the_model_may_be_offered_in_its_group_with_the_monitor_off_by_default()
    {
        await using var fx = new HarnessFixture();
        await fx.RegisterAsync(Agent());
        using var operators = fx.OperatorClient();

        var list = (await ListAsync(operators)).Tools;

        list.Single(t => t.Name == "monitor").Should().Match<ToolSwitchInfo>(t => !t.On && t.Switchable && t.Group == ToolGroups.Assistant && t.Standing == 0);
        list.Single(t => t.Name == "cron_create").Should().Match<ToolSwitchInfo>(t => t.On && t.Group == ToolGroups.Schedules && t.Standing == 0);
        list.Single(t => t.Name == "question").Switchable.Should().BeFalse("the loop stands on it");
        list.Where(t => t.Group == ToolGroups.Agent).Select(t => t.Name).Should().Equal("get_status", "restart_server");
        list.Should().OnlyContain(t => t.By == null && t.At == null, "nothing has been switched");
        Current(fx).Prompt.Tools.Should().NotContain(t => t.Name == "monitor");
    }

    [Fact]
    public async Task A_switch_reaches_the_next_turn_under_a_new_profile_with_nothing_restarted()
    {
        await using var fx = new HarnessFixture();
        var first = await fx.RegisterAsync(Agent());
        using var operators = fx.OperatorClient(subject: "rae");

        var answer = await SwitchAsync(operators, "monitor", on: true);

        answer.StatusCode.Should().Be(HttpStatusCode.OK);
        (await answer.Content.ReadFromJsonAsync(Json.ToolSwitchList))!.Tools.Single(t => t.Name == "monitor")
            .Should().Match<ToolSwitchInfo>(t => t.On && t.By == "rae" && t.At == fx.Clock.GetUtcNow());
        Current(fx).Hash.Should().NotBe(first, "the profile the model is offered changed");

        await using (var turn = await fx.OpenTurnAsync(hash: ""))
            await turn.ReadToEndAsync();

        fx.Scheduler.Requests.Last().Tools!.Select(t => t.Name).Should().Contain("monitor", "a turn naming no profile runs under the current one");
    }

    [Fact]
    public async Task An_agent_tool_switched_off_leaves_the_tools_the_skills_and_the_person_s_catalog_and_is_denied()
    {
        await using var fx = new HarnessFixture();
        await fx.RegisterAsync(Agent());
        using var operators = fx.OperatorClient();
        using var plain = fx.Client();

        (await SwitchAsync(operators, "restart_server", on: false)).StatusCode.Should().Be(HttpStatusCode.OK);

        var current = Current(fx);
        current.Profile.Tools.Select(t => t.Name).Should().Equal("get_status");
        current.Profile.Skills.Single().AllowedTools.Should().Equal("get_status");
        current.Profile.Permissions.Should().ContainSingle(r => r.Permission == "restart_server" && r.Pattern == "*" && r.Action == PermissionActions.Deny);
        current.Prompt.Tools.Should().NotContain(t => t.Name == "restart_server");
        var catalog = (await (await plain.GetAsync(HarnessRoutes.Tools)).Content.ReadFromJsonAsync(Json.ToolList))!;
        catalog.Tools.Select(t => t.Name).Should().Equal("get_status");
        (await ListAsync(operators)).Tools.Single(t => t.Name == "restart_server").On.Should().BeFalse("the operators still see it, to switch it back");
    }

    [Fact]
    public async Task A_definition_registered_again_keeps_the_switches_and_a_switch_outlives_the_harness()
    {
        await using var fx = new HarnessFixture();
        await fx.RegisterAsync(Agent());
        using var operators = fx.OperatorClient();
        await SwitchAsync(operators, "cron_create", on: false);

        await fx.RegisterAsync(Agent() with { PromptAppendix = "You manage game servers, carefully." });

        Current(fx).Prompt.Tools.Should().NotContain(t => t.Name == "cron_create");
        new SqliteToolSwitchStore(Options.Create(new ConversationOptions { DatabasePath = Path.Combine(fx.Root, "state.db") }))
            .All().Should().ContainSingle(s => s.Plugin == "kgsm" && s.Tool == "cron_create" && !s.On && s.By == "operator-1");
    }

    [Fact]
    public async Task Only_an_operator_switches_and_a_fixed_or_unknown_tool_is_refused()
    {
        await using var fx = new HarnessFixture();
        await fx.RegisterAsync(Agent());
        using var operators = fx.OperatorClient();
        using var plain = fx.Client();

        (await plain.GetAsync(HarnessRoutes.ToolSwitches)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await SwitchAsync(plain, "monitor", on: true)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await SwitchAsync(operators, "question", on: false)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await SwitchAsync(operators, "no_such_tool", on: false)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ListAsync(operators)).Tools.Should().OnlyContain(t => t.By == null, "nothing refused was kept");
    }

    [Fact]
    public async Task A_host_s_default_turns_a_tool_on_for_every_agent_no_operator_has_switched()
    {
        await using var fx = new HarnessFixture(settings: new Dictionary<string, string?> { ["Harness:Tools:Defaults:monitor"] = "true" });
        await fx.RegisterAsync(Agent());

        Current(fx).Prompt.Tools.Should().Contain(t => t.Name == "monitor");
    }
}
