using System.Net;
using System.Net.Http.Json;

using TheKrystalShip.Assistant.Front.Identity;
using TheKrystalShip.Assistant.Front.Relay;

namespace TheKrystalShip.Assistant.Front.Tests;

public class ManifestTests
{
    [Fact]
    public async Task The_manifest_declares_drawing_and_the_models_in_the_assistant_namespace_without_a_sign_in()
    {
        await using var fx = new FrontFixture();

        var answer = await fx.Client().GetAsync("/.well-known/tks-actions.json");

        answer.StatusCode.Should().Be(HttpStatusCode.OK);
        var manifest = await answer.Content.ReadFromJsonAsync(FrontJsonContext.Default.ActionManifest);
        manifest!.SchemaVersion.Should().Be(1);
        manifest.Component.Should().Be("assistant");
        manifest.Actions.Select(a => $"{manifest.Component}:{a.Id}").Should().Equal(AssistantApplication.Draw, AssistantApplication.Models);
    }
}
