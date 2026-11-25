using System.Net;
using System.Net.Http.Json;
using System.Text;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Agent.Plugin.Tests;

/// <summary>
/// The sync routes reach the harness through a plugin that takes client-registered profiles, for the person signed in
/// and no other, and through no other plugin.
/// </summary>
public class SyncRelayTests
{
    private static readonly AgentContractsJsonContext Contracts = AgentContractsJsonContext.Default;

    private static Action<IServiceCollection> ClientsAllowed => services =>
        services.Configure<AssistantPluginOptions>(o => o.ClientProfiles = true);

    [Fact]
    public async Task A_person_signed_in_at_a_client_plugin_reads_and_writes_their_own_stores_through_the_relay()
    {
        await using var fx = await new PluginFixture(services: ClientsAllowed).StartAsync();
        await fx.WaitForRegistrationAsync();
        var memories = fx.HarnessServices.GetRequiredService<IMemoryStore>();
        await memories.WriteAsync("u1", new MemoryRecord("tea", "Likes tea", "", DateTimeOffset.UtcNow, null, "notes"));
        await memories.WriteAsync("u2", new MemoryRecord("secret", "Not u1's", "", DateTimeOffset.UtcNow, null, "notes"));
        using var browser = fx.Browser("u1");

        var page = await browser.GetFromJsonAsync("/assistant/sync/memory?after=0", Contracts.KeyedSyncPage);

        page!.Entries.Should().ContainSingle().Which.Key.Should().Be("tea");

        // Entries already held change nothing, and a write larger than an ordinary relayed body goes through.
        using var held = await browser.PostAsJsonAsync("/assistant/sync/memory", new KeyedSyncPush { Entries = page.Entries }, Contracts.KeyedSyncPush);
        (await held.Content.ReadFromJsonAsync(Contracts.SyncWriteResult))!.Held.Should().Be(1);

        var padding = new string('x', 2 * 1024 * 1024);
        using var large = await browser.PostAsync(
            "/assistant/sync/conversations",
            new StringContent($$"""{"entries":[],"attachments":[],"padding":"{{padding}}"}""", Encoding.UTF8, "application/json"));
        large.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_plugin_that_takes_no_client_profiles_does_not_relay_the_sync_routes()
    {
        await using var fx = await new PluginFixture().StartAsync();
        await fx.WaitForRegistrationAsync();
        using var browser = fx.Browser("u1");

        using var read = await browser.GetAsync("/assistant/sync/memory");

        read.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_request_cannot_name_another_person()
    {
        await using var fx = await new PluginFixture(services: ClientsAllowed).StartAsync();
        await fx.WaitForRegistrationAsync();
        using var browser = fx.Browser("u1");

        using var other = await browser.GetAsync("/assistant/people/u2/sync/memory");

        other.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }
}
