using System.Net;
using System.Net.Http.Json;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Harness.Tests;

public class AuthTests
{
    [Fact]
    public async Task Health_needs_no_key()
    {
        await using var fx = new HarnessFixture();
        using var client = fx.Client(key: null);

        var response = await client.GetAsync(HarnessRoutes.Health);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-a-key")]
    public async Task A_request_without_a_known_key_is_unauthorized_on_every_route(string? key)
    {
        await using var fx = new HarnessFixture();
        using var client = fx.Client(key);

        var responses = new[]
        {
            await client.PutAsync(HarnessRoutes.Profile("kgsm"), JsonContent.Create(Profiles.Kgsm(), AgentContractsJsonContext.Default.PluginProfile)),
            await client.PostAsync(HarnessRoutes.Turns, JsonContent.Create(new TurnRequest(), AgentContractsJsonContext.Default.TurnRequest)),
            await client.PostAsync(HarnessRoutes.Complete, JsonContent.Create(new CompleteRequest(), AgentContractsJsonContext.Default.CompleteRequest)),
            await client.GetAsync(HarnessRoutes.Pending("t_x")),
            await client.DeleteAsync(HarnessRoutes.Turn("t_x")),
        };

        responses.Should().OnlyContain(r => r.StatusCode == HttpStatusCode.Unauthorized);
        var body = await responses[0].Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.HarnessError);
        body!.Error.Should().Be(HarnessErrors.Unauthorized);
    }

    [Fact]
    public async Task A_route_naming_another_plugin_is_forbidden()
    {
        await using var fx = new HarnessFixture();
        using var client = fx.Client(HarnessFixture.KgsmKey);
        var movies = Profiles.Kgsm() with { Id = "movies" };

        var response = await client.PutAsync(
            HarnessRoutes.Profile("movies"), JsonContent.Create(movies, AgentContractsJsonContext.Default.PluginProfile));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var body = await response.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.HarnessError);
        body!.Error.Should().Be(HarnessErrors.Forbidden);
    }

    [Fact]
    public async Task The_key_decides_the_plugin()
    {
        await using var fx = new HarnessFixture();
        var movies = Profiles.Kgsm() with { Id = "movies" };

        var hash = await fx.RegisterAsync(movies, HarnessFixture.MoviesKey);

        hash.Should().Be(movies.ContentHash());
    }

    [Fact]
    public async Task Keys_are_read_again_when_the_file_changes()
    {
        await using var fx = new HarnessFixture();
        var added = Profiles.Kgsm() with { Id = "added" };
        using (var before = fx.Client("key-for-added"))
        {
            var denied = await before.PutAsync(
                HarnessRoutes.Profile("added"), JsonContent.Create(added, AgentContractsJsonContext.Default.PluginProfile));
            denied.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        // One plugin's line removed, another added; the modification time moves so the change is seen.
        await File.WriteAllTextAsync(fx.KeysPath, $"added key-for-added\nmovies {HarnessFixture.MoviesKey}\n");
        File.SetLastWriteTimeUtc(fx.KeysPath, DateTime.UtcNow.AddMinutes(1));

        (await fx.RegisterAsync(added, "key-for-added")).Should().NotBeEmpty();
        using var revoked = fx.Client(HarnessFixture.KgsmKey);
        var response = await revoked.PutAsync(
            HarnessRoutes.Profile("kgsm"), JsonContent.Create(Profiles.Kgsm(), AgentContractsJsonContext.Default.PluginProfile));
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_missing_key_file_holds_no_keys()
    {
        await using var fx = new HarnessFixture();
        File.Delete(fx.KeysPath);

        using var client = fx.Client(HarnessFixture.KgsmKey);
        var response = await client.PutAsync(
            HarnessRoutes.Profile("kgsm"), JsonContent.Create(Profiles.Kgsm(), AgentContractsJsonContext.Default.PluginProfile));

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_plugin_may_hold_several_keys()
    {
        await using var fx = new HarnessFixture();
        await File.WriteAllTextAsync(fx.KeysPath, $"kgsm {HarnessFixture.KgsmKey}\nkgsm second-key\n");
        File.SetLastWriteTimeUtc(fx.KeysPath, DateTime.UtcNow.AddMinutes(1));

        (await fx.RegisterAsync(Profiles.Kgsm(), "second-key")).Should().NotBeEmpty();
        (await fx.RegisterAsync(Profiles.Kgsm(), HarnessFixture.KgsmKey)).Should().NotBeEmpty();
    }
}
