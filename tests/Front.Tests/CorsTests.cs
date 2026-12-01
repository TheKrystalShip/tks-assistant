using System.Net;

namespace TheKrystalShip.Assistant.Front.Tests;

public class CorsTests
{
    private static HttpRequestMessage Preflight(string origin, string path = "/turn", string method = "POST")
    {
        var request = new HttpRequestMessage(HttpMethod.Options, path);
        request.Headers.Add("Origin", origin);
        request.Headers.Add("Access-Control-Request-Method", method);
        request.Headers.Add("Access-Control-Request-Headers", "authorization,content-type,x-time-zone,x-assistant-origin");
        return request;
    }

    [Theory]
    [InlineData(FrontFixture.GalleyOrigin)]
    [InlineData(FrontFixture.KgsmOrigin)]
    public async Task A_configured_site_may_call_with_the_headers_the_chat_sends_and_no_cookies(string origin)
    {
        await using var fx = new FrontFixture();

        var response = await fx.Client().SendAsync(Preflight(origin));

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        response.Headers.GetValues("Access-Control-Allow-Origin").Should().Equal(origin);
        var headers = string.Join(",", response.Headers.GetValues("Access-Control-Allow-Headers"));
        headers.Should().Contain("Authorization").And.Contain("Content-Type").And.Contain("X-Time-Zone").And.Contain("X-Assistant-Origin");
        string.Join(",", response.Headers.GetValues("Access-Control-Allow-Methods")).Should().Contain("PUT").And.Contain("DELETE").And.Contain("PATCH");
        response.Headers.Contains("Access-Control-Allow-Credentials").Should().BeFalse();
    }

    [Fact]
    public async Task A_site_the_front_was_not_configured_for_is_refused_and_told_nothing()
    {
        await using var fx = new FrontFixture();

        var response = await fx.Client().SendAsync(Preflight("https://evil.test"));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        response.Headers.Contains("Access-Control-Allow-Origin").Should().BeFalse();
        response.Headers.Contains("Access-Control-Allow-Methods").Should().BeFalse();
    }

    [Fact]
    public async Task A_real_answer_names_the_origin_it_was_asked_from_and_only_a_configured_one()
    {
        await using var fx = new FrontFixture();
        var site = fx.Auth.Site("una", FrontFixture.GalleyAudience);

        var allowed = await fx.Client(site, FrontFixture.GalleyOrigin).GetAsync("/conversations");
        allowed.Headers.GetValues("Access-Control-Allow-Origin").Should().Equal(FrontFixture.GalleyOrigin);
        allowed.Headers.GetValues("Vary").Should().Contain("Origin");
        allowed.Headers.Contains("Access-Control-Allow-Credentials").Should().BeFalse();

        var refused = await fx.Client(site, "https://evil.test").GetAsync("/conversations");
        refused.Headers.Contains("Access-Control-Allow-Origin").Should().BeFalse();
    }

    [Fact]
    public async Task A_refusal_carries_the_headers_too_so_the_page_can_read_it()
    {
        await using var fx = new FrontFixture();

        var response = await fx.Client(origin: FrontFixture.KgsmOrigin).GetAsync("/conversations");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        response.Headers.GetValues("Access-Control-Allow-Origin").Should().Equal(FrontFixture.KgsmOrigin);
    }

    [Fact]
    public async Task The_anonymous_button_route_and_health_answer_a_configured_origin_too()
    {
        await using var fx = new FrontFixture();

        var preflight = await fx.Client().SendAsync(Preflight(FrontFixture.GalleyOrigin, "/push/actions/handle"));
        preflight.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var health = await fx.Client(origin: FrontFixture.GalleyOrigin).GetAsync("/health");
        health.Headers.GetValues("Access-Control-Allow-Origin").Should().Equal(FrontFixture.GalleyOrigin);
    }
}
