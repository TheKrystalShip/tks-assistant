using System.Net;
using System.Text.Json;

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Plugin.Tests.Notes;

namespace TheKrystalShip.Agent.Plugin.Tests;

/// <summary>The review routes as the plugin relays them: its own permission in front, the harness's answer behind.</summary>
public class ReviewRelayTests
{
    /// <summary>A plugin's own permission: reviewers carry the admin role.</summary>
    private sealed class AdminsReview : IPluginReviewAccess
    {
        public ValueTask<bool> MayReviewAsync(PluginPerson person, HttpContext http) =>
            ValueTask.FromResult(http.Request.Headers["X-Role"] == "admin");
    }

    private static Action<IServiceCollection> Admins => s => s.AddSingleton<IPluginReviewAccess, AdminsReview>();

    private static async Task SpeakAsync(PluginFixture fx, string subject, string conversation, string prompt)
    {
        fx.Scheduler.Enqueue(Steps.Say("ok"));
        using var person = fx.Browser(subject, subject);
        await using var stream = await fx.TurnAsync(person, prompt, conversation);
        await stream.ReadToEndAsync();
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    [Theory]
    [InlineData("/assistant/review/people")]
    [InlineData("/assistant/review/conversations")]
    [InlineData("/assistant/review/people/u1/conversations/c1")]
    [InlineData("/assistant/review/usage")]
    public async Task Without_a_review_access_everybody_is_refused(string path)
    {
        await using var fx = await new PluginFixture().StartAsync();
        using var browser = fx.Browser(role: "admin");

        var response = await browser.GetAsync(path);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await ReadAsync(response)).GetProperty("code").GetString().Should().Be("forbidden");
    }

    [Fact]
    public async Task A_person_the_plugin_does_not_allow_is_refused_and_one_it_allows_reads()
    {
        await using var fx = await new PluginFixture(services: Admins).StartAsync();
        await SpeakAsync(fx, "u1", "c1", "hello there");
        await SpeakAsync(fx, "u2", "c9", "other person");

        using var writer = fx.Browser(role: "writer");
        (await writer.GetAsync("/assistant/review/people")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        using var admin = fx.Browser("boss", "Boss", role: "admin");
        var people = await ReadAsync(await admin.GetAsync("/assistant/review/people"));
        people.GetProperty("people").EnumerateArray().Select(p => p.GetProperty("subject").GetString())
            .Should().BeEquivalentTo("u1", "u2");

        var usage = await ReadAsync(await admin.GetAsync("/assistant/review/usage"));
        usage.GetProperty("turns").GetInt32().Should().Be(2);
        usage.GetProperty("people").GetInt32().Should().Be(2);
    }

    [Fact]
    public async Task The_query_reaches_the_harness_and_a_transcript_of_another_person_reads()
    {
        await using var fx = await new PluginFixture(services: Admins).StartAsync();
        await SpeakAsync(fx, "u1", "c1", "hello there");
        await SpeakAsync(fx, "u2", "c9", "other person");
        using var admin = fx.Browser("boss", "Boss", role: "admin");

        var list = await ReadAsync(await admin.GetAsync("/assistant/review/conversations?person=u2&limit=5"));
        list.GetProperty("total").GetInt32().Should().Be(1);
        var only = list.GetProperty("conversations")[0];
        only.GetProperty("person").GetString().Should().Be("u2");
        only.GetProperty("id").GetString().Should().Be("c9");

        var transcript = await ReadAsync(await admin.GetAsync("/assistant/review/people/u2/conversations/c9"));
        transcript.GetProperty("entries")[0].GetProperty("turn").GetProperty("prompt").GetString().Should().Be("other person");

        (await admin.GetAsync("/assistant/review/people/u2/conversations/missing")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await admin.GetAsync("/assistant/review/conversations?limit=0")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_sign_in_that_says_nobody_is_signed_in_is_a_401_before_the_permission_is_asked()
    {
        await using var fx = await new PluginFixture(services: Admins).StartAsync();
        using var nobody = fx.Plugin.GetTestClient();

        (await nobody.GetAsync("/assistant/review/people")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }
}
