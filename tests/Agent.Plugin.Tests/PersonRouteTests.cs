using System.Net;
using System.Text;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

using TheKrystalShip.Harness.Auth;

namespace TheKrystalShip.Agent.Plugin.Tests;

/// <summary>
/// The relay passes the routes the harness marks for a person through by construction: a route the harness
/// gains reaches the site with no change to the plugin, and an unmarked one never does.
/// </summary>
public class PersonRouteTests
{
    // Routes the harness of the test gains after the plugin was written: one a person may reach, one only
    // the plugin may, and one that would let a caller name another person if it were relayed as written.
    private static void Gain(WebApplication harness)
    {
        harness.MapGet("/people/{subject}/probe/{id}", (HttpContext http, string subject, string id) =>
                Results.Text($"{subject}|{id}|{http.Request.QueryString.Value}"))
            .PersonReachable();
        harness.MapPost("/people/{subject}/probe", async (HttpContext http, string subject) =>
            {
                using var reader = new StreamReader(http.Request.Body);
                return Results.Text($"{subject}|{await reader.ReadToEndAsync()}");
            })
            .PersonReachable();
        harness.MapGet("/people/{subject}/plugin-only", (string subject) => Results.Text("secret " + subject));
        harness.MapGet("/people/{subject}/probe/{id}/download", (string id) => Results.Text("bytes of " + id, "text/plain"))
            .PersonReachable(download: true);
        harness.MapGet("/probe/open", () => Results.Text("open")).PersonReachable();
        harness.MapGet("/people/{subject}/twice/{subject2}/{other}", (string subject) => Results.Text(subject)).PersonReachable();
    }

    private static async Task<PluginFixture> StartAsync()
    {
        var fx = new PluginFixture(harnessRoutes: Gain);
        await fx.StartAsync();
        return fx;
    }

    [Fact]
    public async Task A_route_the_harness_marks_is_relayed_for_the_signed_in_person_with_no_change_to_the_relay()
    {
        await using var fx = await StartAsync();
        using var browser = fx.Browser("u1");

        var read = await browser.GetAsync("/assistant/probe/7?x=1");

        read.StatusCode.Should().Be(HttpStatusCode.OK);
        (await read.Content.ReadAsStringAsync()).Should().Be("u1|7|?x=1", "the subject is the verified one and the query rides along");
    }

    [Fact]
    public async Task A_marked_route_with_a_body_carries_the_body_and_an_empty_post_carries_an_empty_object()
    {
        await using var fx = await StartAsync();
        using var browser = fx.Browser("u1");

        var sent = await browser.PostAsync("/assistant/probe", new StringContent("""{"a":1}""", Encoding.UTF8, "application/json"));
        var empty = await browser.PostAsync("/assistant/probe", null);

        (await sent.Content.ReadAsStringAsync()).Should().Be("""u1|{"a":1}""");
        (await empty.Content.ReadAsStringAsync()).Should().Be("u1|{}");
    }

    [Fact]
    public async Task A_route_without_a_person_in_its_template_is_relayed_as_it_is()
    {
        await using var fx = await StartAsync();
        using var browser = fx.Browser("u1");

        (await browser.GetStringAsync("/assistant/probe/open")).Should().Be("open");
    }

    [Fact]
    public async Task A_download_route_is_answered_as_a_file_that_never_changes_under_its_address()
    {
        await using var fx = await StartAsync();
        using var browser = fx.Browser("u1");

        var file = await browser.GetAsync("/assistant/probe/9/download");

        file.StatusCode.Should().Be(HttpStatusCode.OK);
        file.Headers.CacheControl!.ToString().Should().Contain("immutable");
        file.Headers.GetValues("X-Content-Type-Options").Should().Equal("nosniff");
    }

    [Theory]
    [InlineData("GET", "/assistant/plugin-only")]
    [InlineData("GET", "/assistant/conversations/c1/changes")]
    [InlineData("POST", "/assistant/conversations/c1/confirmations/h1")]
    [InlineData("DELETE", "/assistant/probe/7")]
    [InlineData("PUT", "/assistant/conversations")]
    [InlineData("PATCH", "/assistant/commands/compact")]
    public async Task A_route_the_harness_does_not_mark_is_not_found_at_the_relay(string method, string path)
    {
        await using var fx = await StartAsync();
        using var browser = fx.Browser("u1");
        fx.Gate.Seen.Clear();

        var response = await browser.SendAsync(new HttpRequestMessage(new HttpMethod(method), path)
        {
            Content = method is "GET" or "DELETE" ? null : new StringContent("{}", Encoding.UTF8, "application/json"),
        });

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        fx.Gate.Seen.Should().NotContain(r => r.Contains("plugin-only") || r.Contains("/changes") || r.Contains("/confirmations/"),
            "nothing unmarked is ever asked of the harness");
    }

    [Theory]
    [InlineData("/assistant/people/u2/conversations")]
    [InlineData("/assistant/people/u1/conversations")]
    [InlineData("/assistant/people/u2/probe/7")]
    public async Task A_person_in_the_path_names_nobody_because_no_marked_route_takes_one(string path)
    {
        await using var fx = await StartAsync();
        using var browser = fx.Browser("u1");

        var response = await browser.GetAsync(path);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_value_that_would_climb_out_of_its_place_is_refused_and_never_sent()
    {
        await using var fx = await StartAsync();
        using var browser = fx.Browser("u1");
        fx.Gate.Seen.Clear();

        var response = await browser.GetAsync("/assistant/probe/%2E%2E");

        response.StatusCode.Should().BeOneOf(HttpStatusCode.BadRequest, HttpStatusCode.NotFound);
        fx.Gate.Seen.Should().NotContain(r => r.StartsWith("GET /people/u1/probe", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_marked_route_answers_to_the_person_of_the_session_and_to_nobody_else()
    {
        await using var fx = await StartAsync();
        using var one = fx.Browser("u1");
        using var two = fx.Browser("u2", "Dos");
        using var nobody = fx.Browser(null);

        (await two.GetStringAsync("/assistant/probe/7")).Should().StartWith("u2|");
        (await one.GetStringAsync("/assistant/probe/7")).Should().StartWith("u1|");
        (await nobody.GetAsync("/assistant/probe/7")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task The_routes_the_plugin_reads_are_the_ones_the_harness_marks_and_the_confirmation_routes_are_not_among_them()
    {
        await using var fx = await StartAsync();
        await fx.WaitForRegistrationAsync();

        var table = await fx.Registration.PersonRoutesAsync();

        table.Find("POST", "/conversations/c1/branches").Should().NotBeNull("branches is marked");
        table.Find("GET", "/memories/limits").Should().NotBeNull();
        table.Find("GET", "/conversations/c1/changes").Should().BeNull();
        table.Find("POST", "/conversations/c1/confirmations/h").Should().BeNull();
        table.Find("GET", "/events").Should().BeNull();
        table.Find("POST", "/probe/x").Should().BeNull();
    }

    [Fact]
    public async Task A_template_that_names_the_person_anywhere_else_is_not_relayed()
    {
        var table = PersonRouteTable.Of(
        [
            new() { Method = "GET", Template = "/people/{subject}/a/{subject}" },
            new() { Method = "GET", Template = "/review/people/{subject}/c" },
            new() { Method = "GET", Template = "/people/{subject}/d/{**rest}" },
            new() { Method = "GET", Template = "/people/{subject}/e/{id}" },
        ]);
        await Task.CompletedTask;

        table.Count.Should().Be(1);
        table.Find("GET", "/e/5")!.PathFor("u1").Should().Be("/people/u1/e/5");
        table.Find("GET", "/e/..").Should().NotBeNull();
        table.Find("GET", "/e/..")!.PathFor("u1").Should().BeNull();
    }
}
