using System.Net.WebSockets;

using TheKrystalShip.Testing;

namespace TheKrystalShip.Assistant.Front.Tests;

/// <summary>What the front does with the connections it has open when it stops, and when the harness does.</summary>
public class StoppingTests
{
    [Fact]
    public async Task A_front_that_stops_ends_its_pages_connections_and_waits_for_none()
    {
        await using var fx = new FrontFixture(listening: true);
        using var page = await SitePage.OpenAsync(fx, fx.Client(fx.Auth.Site("una", FrontFixture.GalleyAudience)), null);

        await fx.App.StopAsync().WaitAsync(Eventually.Ceiling);

        await page.OverAsync();
    }

    [Fact]
    public async Task A_page_s_connection_ends_when_the_harness_ends_it()
    {
        await using var fx = new FrontFixture(listening: true);
        using var page = await SitePage.OpenAsync(fx, fx.Client(fx.Auth.Site("una", FrontFixture.GalleyAudience)), null);

        await fx.Harness.Connections.All.Single(c => c.Opening?.Watches == false).EndAsync();

        await page.OverAsync();
    }
}
