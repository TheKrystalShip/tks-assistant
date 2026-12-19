using System.Net;
using System.Net.Http.Json;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// Whom the harness answers: any program on its own machine, with no key, for the agent each request names; never a page in
/// a browser, which marks its requests with an <c>Origin</c> or <c>Sec-Fetch-Site</c>, or names a host that is not this
/// machine's loopback.
/// </summary>
public class CallerTests
{
    [Fact]
    public async Task A_request_with_no_key_is_answered()
    {
        await using var fx = new HarnessFixture();
        using var client = fx.Client();

        (await client.GetAsync(HarnessRoutes.Conversations("una"))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await fx.Client(agent: null).GetAsync(HarnessRoutes.Health)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_request_names_the_agent_it_acts_for()
    {
        await using var fx = new HarnessFixture();
        using var named = fx.Client(agent: "not-an-agent");
        using var none = fx.Client(agent: null);

        var unknown = await named.DeleteAsync(HarnessRoutes.Turn("t_x"));
        var missing = await none.DeleteAsync(HarnessRoutes.Turn("t_x"));

        unknown.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        missing.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await missing.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.HarnessError))!.Error
            .Should().Be(HarnessErrors.AgentUnknown);
    }

    [Fact]
    public async Task Each_agent_keeps_its_own_turns()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await using var stream = await fx.OpenTurnAsync(hash);
        var turnId = (await stream.UntilAsync("turn.admitted")).Found.Str("turnId")!;

        using var other = fx.Client("movies");
        var elsewhere = await other.DeleteAsync(HarnessRoutes.Turn(turnId));

        elsewhere.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData("https://galley.example")]
    [InlineData("null")]
    [InlineData("http://localhost:5173")]
    public async Task A_request_from_a_page_is_refused_on_every_route(string origin)
    {
        await using var fx = new HarnessFixture();
        using var client = fx.Client();
        client.DefaultRequestHeaders.Add("Origin", origin);

        var responses = new[]
        {
            await client.GetAsync(HarnessRoutes.Health),
            await client.GetAsync(HarnessRoutes.Conversations("una")),
            await client.PostAsync(HarnessRoutes.Turns, JsonContent.Create(new TurnRequest(), AgentContractsJsonContext.Default.TurnRequest)),
        };

        responses.Should().OnlyContain(r => r.StatusCode == HttpStatusCode.Forbidden);
        (await responses[1].Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.HarnessError))!.Error
            .Should().Be(HarnessErrors.NotLocal);
    }

    [Theory]
    [InlineData("cross-site")]
    [InlineData("same-site")]
    [InlineData("none")]
    public async Task A_request_a_browser_sends_with_no_origin_is_refused(string site)
    {
        await using var fx = new HarnessFixture();
        using var client = fx.Client();
        using var request = new HttpRequestMessage(HttpMethod.Get, HarnessRoutes.Conversations("una"));
        request.Headers.Add("Sec-Fetch-Site", site);

        var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await response.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.HarnessError))!.Error
            .Should().Be(HarnessErrors.NotLocal);
    }

    [Theory]
    [InlineData("assistant.example.com")]
    [InlineData("192.168.1.10:8082")]
    [InlineData("rebound.example:8082")]
    public async Task A_request_that_names_a_host_beyond_this_machine_is_refused(string host)
    {
        await using var fx = new HarnessFixture();
        using var client = fx.Client();
        using var request = new HttpRequestMessage(HttpMethod.Get, HarnessRoutes.Conversations("una"));
        request.Headers.Host = host;

        (await client.SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData("localhost")]
    [InlineData("127.0.0.1:8082")]
    [InlineData("[::1]:8082")]
    public async Task A_loopback_host_is_answered(string host)
    {
        await using var fx = new HarnessFixture();
        using var client = fx.Client();
        using var request = new HttpRequestMessage(HttpMethod.Get, HarnessRoutes.Conversations("una"));
        request.Headers.Host = host;

        (await client.SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.OK);
    }
}
