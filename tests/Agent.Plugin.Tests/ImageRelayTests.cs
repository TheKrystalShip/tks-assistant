using System.Net;
using System.Text;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Images;
using TheKrystalShip.Testing;
using TheKrystalShip.Vision;

namespace TheKrystalShip.Agent.Plugin.Tests;

/// <summary>
/// Pictures through a plugin: the capability the plugin vouches for on every turn, the routes it withholds
/// from a person without it, and the frames of a job reaching the person's browser.
/// </summary>
public sealed class ImageRelayTests
{
    private const string ImagesAction = "notes:images";

    /// <summary>A daemon that draws a few bytes at once.</summary>
    private sealed class StubDaemon : IImageBackend
    {
        public static readonly PresetInfo Food = new(
            "food", "Food photography", new PictureSize(512, 512), new PictureSize(768, 512), new PictureSize(512, 768), 393_216, 25, 7);

        public Task<IReadOnlyList<PresetInfo>?> PresetsAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<PresetInfo>?>([Food]);

        public Task<GeneratedImage> GenerateAsync(ImageJob job, IProgress<VisionProgress> progress, CancellationToken cancellationToken)
        {
            progress.Report(new VisionProgress(ProgressStage.Queued, Place: 2));
            progress.Report(new VisionProgress(ProgressStage.Sampling, Step: 3, Of: 25));
            return Task.FromResult(new GeneratedImage(
                new ResolvedJob(job.Preset, job.Prompt, job.Width!.Value, job.Height!.Value, job.Seed!.Value, job.Steps!.Value, job.Cfg!.Value),
                [0x89, 0x50, 0x4E, 0x47]));
        }
    }

    private static PluginFixture Fixture(string? action = null) => new(
        harnessSettings: new Dictionary<string, string?> { ["Images:SocketPath"] = "/nowhere/vision.sock", ["Images:SweepInterval"] = "00:00:00" },
        harnessServices: services =>
        {
            services.RemoveAll<IImageBackend>();
            services.AddSingleton<IImageBackend>(new StubDaemon());
        },
        services: action is null ? null : plugin => plugin.Configure<AssistantPluginOptions>(o => o.ImagesAction = action));

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    private const string Job = """{"conversationId":"c1","job":{"prompt":"a kettle","aspect":"landscape"}}""";

    // ---- the capability -----------------------------------------------------------------------

    private static PluginPerson Person(object? principal) => new("u1", "Una", principal);

    private static TksPrincipal Holding(params string[] actions) =>
        new("u1", "Una", "token", new HashSet<string>(actions, StringComparer.Ordinal));

    [Fact]
    public void With_no_action_set_every_signed_in_person_may_draw()
    {
        var options = new AssistantPluginOptions();

        PluginCapabilities.Allows(options, Person(null), HarnessCapabilities.Images).Should().BeTrue();
        PluginCapabilities.Allows(options, Person(Holding()), HarnessCapabilities.Images).Should().BeTrue();
        PluginCapabilities.Of(options, Person(null)).Should().Equal(HarnessCapabilities.Images);
    }

    [Fact]
    public void With_an_action_set_only_a_person_whose_token_lists_it_may_draw()
    {
        var options = new AssistantPluginOptions { ImagesAction = ImagesAction };

        PluginCapabilities.Allows(options, Person(Holding(ImagesAction)), HarnessCapabilities.Images).Should().BeTrue();
        PluginCapabilities.Allows(options, Person(Holding("notes:use")), HarnessCapabilities.Images).Should().BeFalse();
        PluginCapabilities.Allows(options, Person("a stand-in principal"), HarnessCapabilities.Images).Should().BeFalse("it cannot be checked");
        PluginCapabilities.Allows(options, Person(null), HarnessCapabilities.Images).Should().BeFalse();
        PluginCapabilities.Of(options, Person(Holding("notes:use"))).Should().BeEmpty();
    }

    [Fact]
    public void A_capability_nobody_defined_is_never_held()
    {
        PluginCapabilities.Allows(new AssistantPluginOptions(), Person(null), "teleport").Should().BeFalse();
    }

    // ---- the turn -----------------------------------------------------------------------------

    [Fact]
    public async Task A_person_the_plugin_vouches_for_draws_in_a_turn_and_the_browser_follows_the_job()
    {
        await using var fx = await Fixture().StartAsync();
        fx.Scheduler.Enqueue(Steps.Call(("generate_image", """{"prompt":"a kettle","seed":7}""")), Steps.Say("Here it is."));

        await using var stream = await fx.TurnAsync(fx.Browser(), "draw a kettle");
        var frames = await stream.ReadToEndAsync();

        frames.Select(f => f.Event).Should().ContainInOrder(
            "turn.admitted", "tool.started", "image.queued", "image.progress", "image.ready", "tool.success", "turn.final");
        var queued = frames.Single(f => f.Event == "image.queued");
        (queued.Str("conversationId"), queued.Data.GetProperty("place").GetInt32()).Should().Be(("c1", 2));
        frames.Single(f => f.Event == "image.progress").Data.GetProperty("step").GetInt32().Should().Be(3);
        var ready = frames.Single(f => f.Event == "image.ready");
        ready.Data.GetProperty("image").GetProperty("job").GetProperty("seed").GetInt64().Should().Be(7);
        frames.All(f => f.Data.GetProperty("type").GetString() == f.Event).Should().BeTrue();
        frames.Where(f => f.Event.StartsWith("image.", StringComparison.Ordinal)).Should().OnlyContain(f => f.Id != null);
    }

    [Fact]
    public async Task A_person_the_plugin_does_not_vouch_for_is_refused_the_tool_and_the_routes()
    {
        await using var fx = await Fixture(ImagesAction).StartAsync();
        fx.Scheduler.Enqueue(Steps.Call(("generate_image", """{"prompt":"a kettle"}""")), Steps.Say("I may not."));

        await using var stream = await fx.TurnAsync(fx.Browser(), "draw a kettle");
        var frames = await stream.ReadToEndAsync();

        frames.Select(f => f.Event).Should().NotContain(e => e.StartsWith("image.", StringComparison.Ordinal));
        frames.Single(f => f.Event == "tool.failed").Str("text").Should().StartWith("Failed:").And.Contain("permission");

        using var browser = fx.Browser();
        (await browser.GetAsync("/assistant/images/presets")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await browser.PostAsync("/assistant/images", Json(Job))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_person_without_the_action_still_reads_keeps_and_discards_the_pictures_they_have()
    {
        await using var fx = await Fixture(ImagesAction).StartAsync();
        using var browser = fx.Browser();

        (await browser.GetAsync("/assistant/conversations/c1/images")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await browser.PostAsync("/assistant/conversations/c1/images/img_none/keep", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await browser.PostAsync("/assistant/conversations/c1/images/img_none/discard", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await browser.DeleteAsync("/assistant/images/img_none")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Nobody_reaches_an_image_route()
    {
        await using var fx = await Fixture().StartAsync();
        using var nobody = fx.Browser(subject: null);

        (await nobody.GetAsync("/assistant/images/presets")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await nobody.PostAsync("/assistant/images", Json(Job))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await nobody.GetAsync("/assistant/conversations/c1/images")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    // ---- the form -----------------------------------------------------------------------------

    [Fact]
    public async Task A_submitted_job_reaches_the_harness_as_the_signed_in_person_and_its_frames_reach_the_browser()
    {
        await using var fx = await Fixture().StartAsync();
        using var browser = fx.Browser("u1");
        var presets = await browser.GetStringAsync("/assistant/images/presets");
        presets.Should().Contain("\"available\":true").And.Contain("\"food\"");

        var accepted = await browser.PostAsync("/assistant/images", Json(Job));

        accepted.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var id = System.Text.Json.JsonDocument.Parse(await accepted.Content.ReadAsStringAsync()).RootElement.GetProperty("imageId").GetString()!;
        await Eventually.Holds(
            async () => (await browser.GetStringAsync("/assistant/conversations/c1/images")).Contains(id, StringComparison.Ordinal),
            "the picture is drawn and listed");
        using var bytes = await browser.GetAsync($"/assistant/conversations/c1/images/{id}");
        bytes.StatusCode.Should().Be(HttpStatusCode.OK);
        bytes.Headers.CacheControl!.ToString().Should().Contain("immutable");
        bytes.Headers.GetValues("X-Content-Type-Options").Should().Equal("nosniff");
        (await bytes.Content.ReadAsByteArrayAsync()).Should().Equal(0x89, 0x50, 0x4E, 0x47);

        using var other = fx.Browser("u2");
        (await other.GetAsync($"/assistant/conversations/c1/images/{id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await other.GetStringAsync("/assistant/conversations/c1/images")).Should().NotContain(id);
    }
}
