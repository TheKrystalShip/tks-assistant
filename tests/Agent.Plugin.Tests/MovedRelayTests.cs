using System.Net;
using System.Text;
using System.Text.Json;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Testing;

namespace TheKrystalShip.Agent.Plugin.Tests;

/// <summary>
/// A conversation that runs on another harness is refused a turn through the relay, naming where, and the move
/// call reaches the harness for a person signed in at the plugin, as a client-registered profile's turns do.
/// </summary>
public class MovedRelayTests
{
    private static readonly AgentContractsJsonContext Contracts = AgentContractsJsonContext.Default;

    private static Action<IServiceCollection> ClientsAllowed => services =>
        services.Configure<AssistantPluginOptions>(o => o.ClientProfiles = true);

    private static PluginProfile PhoneProfile() => new()
    {
        Id = "phone",
        PromptAppendix = "You run on a phone.",
        Tools = [],
    };

    private static async Task<string> RegisterAsync(HttpClient client)
    {
        using var response = await client.PutAsync(
            "/assistant/profiles",
            new StringContent(JsonSerializer.Serialize(PhoneProfile(), Contracts.PluginProfile), Encoding.UTF8, "application/json"));
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await System.Net.Http.Json.HttpContentJsonExtensions.ReadFromJsonAsync(response.Content, Contracts.ProfileRegistered))!.Hash;
    }

    [Fact]
    public async Task A_turn_on_a_conversation_that_runs_elsewhere_is_a_conflict_naming_its_home_and_a_move_allows_it()
    {
        await using var fx = await new PluginFixture(services: ClientsAllowed).StartAsync();
        using var phone = fx.Browser();
        var hash = await RegisterAsync(phone);
        fx.Scheduler.Enqueue(Steps.Say("First."));
        await using (var first = await fx.TurnAsync(phone, "hello", profileHash: hash))
            (await first.ReadToEndAsync()).Last().Event.Should().Be("turn.final");

        var store = fx.HarnessServices.GetRequiredService<IConversationStore>();
        (await store.GetHomeAsync("notes", "u1:c1")).Should().Be("server");
        await store.MoveAsync("notes", "u1:c1", "phone-a1b2c3");

        await using (var refused = await fx.TurnAsync(phone, "again", messageId: "m2", profileHash: hash))
        {
            refused.Response.StatusCode.Should().Be(HttpStatusCode.Conflict);
            var body = JsonDocument.Parse(await refused.Response.Content.ReadAsStringAsync()).RootElement;
            body.GetProperty("code").GetString().Should().Be(HarnessErrors.ConversationElsewhere);
            body.GetProperty("home").GetString().Should().Be("phone-a1b2c3");
        }

        using var moved = await phone.PostAsync("/assistant/conversations/c1/move", new StringContent("{}", Encoding.UTF8, "application/json"));
        moved.StatusCode.Should().Be(HttpStatusCode.OK);
        (await System.Net.Http.Json.HttpContentJsonExtensions.ReadFromJsonAsync(moved.Content, Contracts.ConversationInfo))!.Home.Should().Be("server");

        fx.Scheduler.Enqueue(Steps.Say("Second."));
        await using var allowed = await fx.TurnAsync(phone, "again", messageId: "m3", profileHash: hash);
        (await allowed.ReadToEndAsync()).Last().Event.Should().Be("turn.final");
    }

    [Fact]
    public async Task A_move_of_a_conversation_the_harness_holds_nothing_of_takes_it_there_through_the_relay()
    {
        await using var fx = await new PluginFixture(services: ClientsAllowed).StartAsync();
        using var phone = fx.Browser();
        await fx.WaitForRegistrationAsync();

        using var moved = await phone.PostAsync("/assistant/conversations/never/move", new StringContent("{}", Encoding.UTF8, "application/json"));

        moved.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Hiding_a_conversation_through_the_relay_takes_it_out_of_the_list()
    {
        await using var fx = await new PluginFixture(services: ClientsAllowed).StartAsync();
        using var phone = fx.Browser();
        var hash = await RegisterAsync(phone);
        fx.Scheduler.Enqueue(Steps.Say("First."));
        await using (var first = await fx.TurnAsync(phone, "hello", profileHash: hash))
            await first.ReadToEndAsync();

        using var hidden = await phone.DeleteAsync("/assistant/conversations/c1");

        hidden.StatusCode.Should().Be(HttpStatusCode.NoContent);
        JsonDocument.Parse(await phone.GetStringAsync("/assistant/conversations")).RootElement
            .GetProperty("conversations").GetArrayLength().Should().Be(0);
    }
}
