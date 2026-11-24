using System.Net;
using System.Text;
using System.Text.Json;

using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Agent.Plugin.Tests;

/// <summary>Attachments as the plugin relays them: uploaded for the signed-in person, named by a turn, read back.</summary>
public class AttachmentRelayTests
{
    private sealed class AdminsReview : IPluginReviewAccess
    {
        public ValueTask<bool> MayReviewAsync(PluginPerson person, HttpContext http) =>
            ValueTask.FromResult(http.Request.Headers["X-Role"] == "admin");
    }

    // The smallest PNG: one pixel.
    private static readonly byte[] OnePixel = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private static Task<HttpResponseMessage> UploadAsync(HttpClient browser, byte[] bytes, string name) =>
        browser.PostAsync($"/assistant/attachments?name={Uri.EscapeDataString(name)}", new ByteArrayContent(bytes));

    private static async Task<string> UploadedAsync(HttpClient browser, byte[] bytes, string name)
    {
        var response = await UploadAsync(browser, bytes, name);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await ReadAsync(response)).GetProperty("id").GetString()!;
    }

    [Fact]
    public async Task The_limits_are_the_harnesses()
    {
        await using var fx = await new PluginFixture().StartAsync();
        using var browser = fx.Browser();

        var limits = await ReadAsync(await browser.GetAsync("/assistant/attachments/limits"));

        limits.GetProperty("images").GetBoolean().Should().BeTrue();
        limits.GetProperty("maxImages").GetInt32().Should().Be(5);
        limits.GetProperty("imageTokens").GetInt32().Should().Be(1800);
    }

    [Fact]
    public async Task A_turn_carries_the_persons_uploads_to_the_model_and_its_history_lists_them()
    {
        await using var fx = await new PluginFixture().StartAsync();
        using var browser = fx.Browser();
        var file = await UploadedAsync(browser, Encoding.UTF8.GetBytes("max-players=29\n"), "server.properties");
        var picture = await UploadedAsync(browser, OnePixel, "console.png");
        fx.Scheduler.Enqueue(Steps.Say("It allows 29 players."));

        await using (var stream = await fx.TurnAsync(browser, "what is set?", attachments: [file, picture]))
            (await stream.ReadToEndAsync()).Last().Event.Should().Be("turn.final");

        var user = fx.Scheduler.Requests.First().Messages.Last(m => m.Role == LlmRole.User);
        user.Content.Should().StartWith("Attached file `server.properties`:");
        user.Images.Should().ContainSingle().Which.Name.Should().Be("console.png");

        var history = await ReadAsync(await browser.GetAsync("/assistant/conversations/c1"));
        history.GetProperty("entries")[0].GetProperty("turn").GetProperty("attachments").EnumerateArray()
            .Select(a => a.GetProperty("name").GetString()).Should().Equal("server.properties", "console.png");

        var read = await browser.GetAsync($"/assistant/conversations/c1/attachments/{picture}");
        read.StatusCode.Should().Be(HttpStatusCode.OK);
        read.Content.Headers.ContentType!.MediaType.Should().Be("image/png");
        read.Headers.CacheControl!.Private.Should().BeTrue();
        read.Headers.GetValues("X-Content-Type-Options").Should().Equal("nosniff");
        (await read.Content.ReadAsByteArrayAsync()).Should().Equal(OnePixel);

        var text = await browser.GetAsync($"/assistant/conversations/c1/attachments/{file}");
        text.Content.Headers.ContentType!.ToString().Should().Be("text/plain; charset=utf-8");
    }

    [Fact]
    public async Task A_message_may_be_its_attachments_alone()
    {
        await using var fx = await new PluginFixture().StartAsync();
        using var browser = fx.Browser();
        var picture = await UploadedAsync(browser, OnePixel, "console.png");
        fx.Scheduler.Enqueue(Steps.Say("A console."));

        await using var stream = await fx.TurnAsync(browser, null, attachments: [picture]);

        (await stream.ReadToEndAsync()).Last().Event.Should().Be("turn.final");
    }

    [Fact]
    public async Task Another_persons_upload_or_attachment_is_out_of_reach()
    {
        await using var fx = await new PluginFixture().StartAsync();
        using var una = fx.Browser();
        using var ben = fx.Browser("u2", "Ben");
        var picture = await UploadedAsync(una, OnePixel, "console.png");

        var refused = await ben.PostAsync("/assistant/turn", new StringContent(
            JsonSerializer.Serialize(new { prompt = "look", attachments = new[] { picture } }), Encoding.UTF8, "application/json"));
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ReadAsync(refused)).GetProperty("code").GetString().Should().Be("bad-request");

        fx.Scheduler.Enqueue(Steps.Say("A console."));
        await using (var stream = await fx.TurnAsync(una, "look", attachments: [picture]))
            await stream.ReadToEndAsync();

        (await ben.GetAsync($"/assistant/conversations/c1/attachments/{picture}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_file_the_harness_refuses_is_a_refusal_written_for_the_person()
    {
        await using var fx = await new PluginFixture().StartAsync();
        using var browser = fx.Browser();

        var refused = await UploadAsync(browser, [0x00, 0x01, 0x02, 0x03], "tool.bin");

        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await ReadAsync(refused);
        body.GetProperty("code").GetString().Should().Be("attachment-refused");
        body.GetProperty("error").GetString().Should().Contain("`tool.bin`");
    }

    [Fact]
    public async Task A_file_larger_than_any_upload_is_refused_before_it_is_read_whole()
    {
        await using var fx = await new PluginFixture().StartAsync();
        using var browser = fx.Browser();

        var refused = await UploadAsync(browser, new byte[8 * 1024 * 1024 + 1], "huge.png");

        refused.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        (await ReadAsync(refused)).GetProperty("code").GetString().Should().Be("attachment-refused");
        fx.Gate.Seen.Should().NotContain(r => r.Contains("/attachments", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Nobody_signed_in_uploads_nothing()
    {
        await using var fx = await new PluginFixture().StartAsync();
        using var nobody = fx.Browser(subject: null);

        (await UploadAsync(nobody, OnePixel, "console.png")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_reviewer_reads_another_persons_attachment_and_a_person_who_may_not_review_does_not()
    {
        await using var fx = await new PluginFixture(services: s => s.AddSingleton<IPluginReviewAccess, AdminsReview>()).StartAsync();
        using var una = fx.Browser();
        var picture = await UploadedAsync(una, OnePixel, "console.png");
        fx.Scheduler.Enqueue(Steps.Say("A console."));
        await using (var stream = await fx.TurnAsync(una, "look", attachments: [picture]))
            await stream.ReadToEndAsync();
        var path = $"/assistant/review/people/u1/conversations/c1/attachments/{picture}";

        using var writer = fx.Browser("u2", "Ben", role: "writer");
        (await writer.GetAsync(path)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        using var admin = fx.Browser("boss", "Boss", role: "admin");
        var read = await admin.GetAsync(path);
        read.StatusCode.Should().Be(HttpStatusCode.OK);
        (await read.Content.ReadAsByteArrayAsync()).Should().Equal(OnePixel);
    }
}
