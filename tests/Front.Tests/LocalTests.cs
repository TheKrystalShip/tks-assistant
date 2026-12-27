using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Assistant.Front.Harness;

namespace TheKrystalShip.Assistant.Front.Tests;

/// <summary>
/// A front with no identity provider: it signs nobody in, serves its one configured person with every action it decides,
/// opens the agent of the site a request comes from, and keeps out every page but those sites' on this machine.
/// </summary>
public class LocalTests
{
    private static StringContent Json(string json) => RelayTests.Json(json);

    /// <summary>The fixture's two agents, with nothing of identity: no provider, no audience, no application.</summary>
    private static Dictionary<string, string?> Local(Action<Dictionary<string, string?>>? shape = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Front:Auth:Address"] = "",
            ["Front:Auth:ClientSecret"] = "",
            ["Front:Agents:galley:Audience"] = "",
            ["Front:Agents:galley:Application"] = "",
            ["Front:Agents:kgsm:Audience"] = "",
            ["Front:Agents:kgsm:Application"] = "",
            ["Front:Person:Subject"] = "owner",
            ["Front:Person:DisplayName"] = "Owen",
        };
        shape?.Invoke(settings);
        return settings;
    }

    // The front serving galley alone: the fixture's own settings configure kgsm too, so it is bound away.
    private static FrontFixture GalleyFront() => new(Local(), configure: builder =>
        builder.Services.PostConfigure<FrontOptions>(o => o.Agents.Remove("kgsm")));

    [Fact]
    public async Task A_request_from_an_agent_s_site_opens_that_agent_as_the_person_with_every_action()
    {
        await using var fx = new FrontFixture(Local());

        await fx.Client(origin: FrontFixture.KgsmOrigin).PutAsync("/voice", Json("""{"conversationId":"c1","opener":"button"}"""));

        var call = fx.Harness.Calls.Single(c => c.PathOnly == "/people/owner/voice");
        call.Agent.Should().Be("kgsm");
        var voice = JsonSerializer.Deserialize(call.Body, AgentContractsJsonContext.Default.VoiceOpen)!;
        (voice.DisplayName, voice.MayDraw, voice.MayManageKnowledge).Should().Be(("Owen", true, true));
    }

    [Fact]
    public async Task The_actions_a_site_s_token_grants_are_all_the_person_s()
    {
        await using var fx = new FrontFixture(Local());
        using var client = fx.Client(origin: FrontFixture.GalleyOrigin);

        (await client.GetAsync("/review/people")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/models")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/images/presets")).StatusCode.Should().Be(HttpStatusCode.OK);
        fx.Harness.Calls.Select(c => c.PathOnly).Should().Contain(["/review/people", "/models", "/people/owner/images/presets"]);
    }

    [Fact]
    public async Task Nothing_is_asked_of_an_identity_provider_and_no_grant_is_kept()
    {
        await using var fx = new FrontFixture(Local());

        (await fx.Client(origin: FrontFixture.GalleyOrigin).GetAsync("/conversations")).StatusCode.Should().Be(HttpStatusCode.OK);

        (fx.Auth.Exchanges, fx.Auth.Starts, fx.Auth.ProductTokens, fx.Auth.ClientTokens).Should().Be((0, 0, 0, 0));
        fx.Harness.Calls.Should().NotContain(c => c.PathOnly.EndsWith("/resume"));
    }

    [Fact]
    public async Task A_page_of_an_agent_s_site_opens_a_connection_with_no_sign_in()
    {
        await using var harness = new InProcessHarness();
        await using var fx = new FrontFixture(Local(), builder =>
        {
            builder.Services.RemoveAll<HarnessClient>();
            builder.Services.AddSingleton(harness.Client());
        });

        using var page = await SitePage.OpenAsync(fx, fx.Client(origin: FrontFixture.GalleyOrigin), FrontFixture.GalleyOrigin);

        (await page.AskAsync("no/such", "{}")).Should().Contain("-32601", "the agent answers on it");
    }

    [Fact]
    public async Task A_program_that_names_no_site_opens_the_front_s_only_agent()
    {
        await using var fx = GalleyFront();

        await fx.Client().GetAsync("/conversations");

        fx.Harness.Calls.Single(c => c.PathOnly == "/people/owner/conversations").Agent.Should().Be("galley");
    }

    [Fact]
    public async Task A_program_that_names_no_site_of_a_front_with_several_agents_is_told_to_open_one_from_its_site()
    {
        await using var fx = new FrontFixture(Local());

        var response = await fx.Client().GetAsync("/conversations");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain(HarnessErrors.AgentUnknown);
        fx.Harness.Calls.Should().NotContain(c => c.PathOnly.EndsWith("/conversations"));
    }

    [Theory]
    [InlineData("https://evil.test")]
    [InlineData("null")]
    [InlineData("http://localhost:5173")]
    public async Task A_page_of_any_other_site_is_refused_on_every_route(string origin)
    {
        await using var fx = new FrontFixture(Local());
        using var client = fx.Client(origin: origin);

        var responses = new[]
        {
            await client.GetAsync("/health"),
            await client.GetAsync("/conversations"),
            await client.PostAsync("/acp", Json("{}")),
        };

        responses.Should().OnlyContain(r => r.StatusCode == HttpStatusCode.Forbidden);
        (await responses[1].Content.ReadAsStringAsync()).Should().Contain(HarnessErrors.NotLocal);
        fx.Harness.Calls.Should().NotContain(c => c.PathOnly.EndsWith("/conversations"));
    }

    [Theory]
    [InlineData("cross-site")]
    [InlineData("same-site")]
    public async Task Another_site_s_page_that_sends_no_origin_is_refused(string site)
    {
        await using var fx = GalleyFront();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/conversations/c1/attachments/a1");
        request.Headers.Add("Sec-Fetch-Site", site);

        (await fx.Client().SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("same-origin")]
    public async Task A_person_opening_the_address_themselves_is_answered(string site)
    {
        await using var fx = GalleyFront();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/health");
        request.Headers.Add("Sec-Fetch-Site", site);

        (await fx.Client().SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("assistant.example.com")]
    [InlineData("192.168.1.10:8083")]
    [InlineData("rebound.example:8083")]
    public async Task A_request_that_names_a_host_beyond_this_machine_is_refused(string host)
    {
        await using var fx = new FrontFixture(Local());
        using var request = new HttpRequestMessage(HttpMethod.Get, "/conversations");
        request.Headers.Host = host;
        request.Headers.Add("Origin", FrontFixture.GalleyOrigin);

        (await fx.Client().SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_front_that_signs_people_in_answers_the_host_its_proxy_names()
    {
        await using var fx = new FrontFixture();
        var site = fx.Auth.Site("una", FrontFixture.GalleyAudience);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/conversations");
        request.Headers.Host = "assistant.example.com";

        (await fx.Client(site, FrontFixture.GalleyOrigin).SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("Front:Auth:ClientSecret", "secret", "*ClientSecret is set without Front:Auth:Address*")]
    [InlineData("Front:Agents:galley:Audience", "galley-api", "*Front:Agents:galley names an audience*")]
    [InlineData("Front:Agents:kgsm:Application", "kgsm", "*Front:Agents:kgsm names an audience or an application*")]
    [InlineData("Front:HeaderSource:Listen", "unix:/run/x/headers.sock", "*HeaderSource:Listen is set without*")]
    [InlineData("Front:Agents:kgsm:Origin", "", "*Front:Agents:kgsm has no origin*")]
    [InlineData("Front:Agents:kgsm:Origin", FrontFixture.GalleyOrigin + "/", "*two agents with one origin*")]
    public void A_front_with_no_identity_provider_given_any_of_identity_does_not_start(string key, string value, string problem)
    {
        var start = () => new FrontFixture(Local(s => s[key] = value));

        start.Should().Throw<OptionsValidationException>().WithMessage(problem);
    }

    [Fact]
    public void A_front_with_an_identity_provider_and_no_secret_does_not_start()
    {
        var start = () => new FrontFixture(new Dictionary<string, string?> { ["Front:Auth:ClientSecret"] = "" });

        start.Should().Throw<OptionsValidationException>().WithMessage("*ClientSecret is not set*");
    }

    [Theory]
    [InlineData("http://0.0.0.0:8083")]
    [InlineData("http://192.168.1.10:8083")]
    [InlineData("http://+:8083")]
    public void A_front_with_no_identity_provider_listens_on_this_machine_alone(string listen)
    {
        var build = () => FrontHost.Build([$"--Front:Listen={listen}"]);

        build.Should().Throw<InvalidOperationException>().WithMessage("*Front:Listen*not a loopback address*");
    }

    [Fact]
    public async Task The_front_serves_its_page_and_the_page_opens_the_agent_whose_origin_is_the_front_s_own()
    {
        var page = Path.Combine(Path.GetTempPath(), "front-page-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(page, "assets"));
        File.WriteAllText(Path.Combine(page, "index.html"), "<!doctype html><p>the chat</p>");
        File.WriteAllText(Path.Combine(page, "assets", "app.js"), "export {};");
        File.WriteAllText(Path.Combine(page, "assets", "silero_vad.onnx"), "a model");
        try
        {
            // The test server answers as localhost, so the page's origin is http://localhost.
            await using var fx = new FrontFixture(Local(s =>
            {
                s["Front:PageDirectory"] = page;
                s["Front:Agents:galley:Origin"] = "http://localhost";
            }));
            using var opened = new HttpRequestMessage(HttpMethod.Get, "/");
            opened.Headers.Add("Sec-Fetch-Site", "none");
            using var asset = new HttpRequestMessage(HttpMethod.Get, "/assets/app.js");
            asset.Headers.Add("Sec-Fetch-Site", "same-origin");

            var index = await fx.Client().SendAsync(opened);
            var script = await fx.Client().SendAsync(asset);
            await fx.Client(origin: "http://localhost").GetAsync("/conversations");

            index.StatusCode.Should().Be(HttpStatusCode.OK);
            (await index.Content.ReadAsStringAsync()).Should().Contain("the chat");
            script.StatusCode.Should().Be(HttpStatusCode.OK);
            fx.Harness.Calls.Single(c => c.PathOnly.EndsWith("/conversations")).Agent.Should().Be("galley");
            // The voice detector's model, without which a page never hears that the person talks over the assistant.
            (await fx.Client().GetAsync("/assets/silero_vad.onnx")).StatusCode.Should().Be(HttpStatusCode.OK);
            (await fx.Client().GetAsync("/no-such-file.js")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await fx.Client(origin: "https://evil.test").GetAsync("/")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
        finally
        {
            Directory.Delete(page, recursive: true);
        }
    }

    [Fact]
    public async Task A_read_of_the_front_s_own_page_opens_the_agent_whose_origin_is_the_front_s_own_among_several()
    {
        // The test server answers as localhost; kgsm keeps a site of its own.
        await using var fx = new FrontFixture(Local(s => s["Front:Agents:galley:Origin"] = "http://localhost"));
        using var read = new HttpRequestMessage(HttpMethod.Get, "/conversations");
        read.Headers.Add("Sec-Fetch-Site", "same-origin");

        var response = await fx.Client().SendAsync(read);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        fx.Harness.Calls.Single(c => c.PathOnly.EndsWith("/conversations")).Agent.Should().Be("galley");
    }

    [Fact]
    public async Task The_harness_s_answer_reaches_the_site_with_the_site_s_origin_allowed()
    {
        await using var fx = new FrontFixture(Local());

        var response = await fx.Client(origin: FrontFixture.GalleyOrigin).GetAsync("/agent");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.GetValues("Access-Control-Allow-Origin").Should().Equal(FrontFixture.GalleyOrigin);
        (await response.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.AgentInfo))!.Id.Should().Be("galley");
    }
}
