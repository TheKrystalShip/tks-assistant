using System.Net;
using System.Text;
using System.Net.Http.Json;
using System.Text.Json;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Profiles;

namespace TheKrystalShip.Agent.Plugin.Tests;

/// <summary>
/// A client-registered profile interrupts its turn when a tool call does not answer, and the plugin's own profiles keep the
/// default; a continuation is relayed to the harness, with the refusals the harness gives it.
/// </summary>
public class ClientContinueTests
{
    private static readonly AgentContractsJsonContext Contracts = AgentContractsJsonContext.Default;

    private static Action<IServiceCollection> ClientsAllowed => services =>
        services.Configure<AssistantPluginOptions>(o => o.ClientProfiles = true);

    private static PluginProfile PhoneProfile() => new()
    {
        Id = "phone",
        PromptAppendix = "You run on a phone.",
        Tools =
        [
            new ProfileTool
            {
                Name = "read_calendar",
                Description = "Reads the phone's calendar.",
                Parameters = JsonDocument.Parse("""{"type":"object","properties":{"day":{"type":"string"}},"required":["day"]}""").RootElement,
                Class = ToolClasses.Read,
            },
        ],
    };

    [Fact]
    public async Task A_client_profile_interrupts_on_a_tool_that_does_not_answer_and_the_plugins_own_profiles_do_not()
    {
        await using var fx = await new PluginFixture(services: ClientsAllowed).StartAsync();
        await fx.WaitForRegistrationAsync();
        using var phone = fx.Browser();

        using var response = await phone.PutAsync(
            "/assistant/profiles",
            new StringContent(JsonSerializer.Serialize(PhoneProfile(), Contracts.PluginProfile), Encoding.UTF8, "application/json"));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var registered = (await response.Content.ReadFromJsonAsync(Contracts.ProfileRegistered))!;
        var profiles = fx.HarnessServices.GetRequiredService<ProfileRegistry>().All();
        profiles.Single(p => p.Hash == registered.Hash).Profile.ToolTimeout.Should().Be(ToolTimeouts.Interrupt);
        profiles.Where(p => p.Hash != registered.Hash).Should().NotBeEmpty()
            .And.OnlyContain(p => p.Profile.ToolTimeout == null);
    }

    [Fact]
    public async Task A_continuation_that_carries_a_prompt_is_refused_and_one_with_nothing_to_continue_is_refused_as_such()
    {
        await using var fx = await new PluginFixture().StartAsync();
        await fx.WaitForRegistrationAsync();
        using var browser = fx.Browser();

        using var withPrompt = await browser.PostAsync(
            "/assistant/turn", new StringContent("""{"conversationId":"c1","continue":true,"prompt":"again"}""", Encoding.UTF8, "application/json"));
        withPrompt.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        using var nothing = await browser.PostAsync(
            "/assistant/turn", new StringContent("""{"conversationId":"c1","continue":true}""", Encoding.UTF8, "application/json"));
        nothing.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await nothing.Content.ReadAsStringAsync()).Should().Contain(HarnessErrors.NothingToContinue);
    }
}
