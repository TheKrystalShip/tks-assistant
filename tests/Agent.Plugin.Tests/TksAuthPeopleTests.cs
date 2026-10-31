using System.Net;
using System.Security.Cryptography;

using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace TheKrystalShip.Agent.Plugin.Tests;

/// <summary>The identity provider of a test: it signs the access tokens a plugin checks, with a clock of the test's own.</summary>
internal sealed class TestProvider : IDisposable
{
    public const string Issuer = "https://id.test";
    public const string Audience = "notes-site";
    public const string Use = "notes:use";

    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero));

    public DateTimeOffset ExpiresAt => Clock.GetUtcNow().AddMinutes(10);

    public string Mint(
        string subject = "u1", string? name = "Una", string[]? actions = null, string? actor = null, string audience = Audience,
        string type = "at+jwt", TimeSpan? expiresIn = null, string? username = null)
    {
        var claims = new Dictionary<string, object> { ["sub"] = subject, ["tks_actions"] = actions ?? [Use] };
        if (name is not null) claims["name"] = name;
        if (username is not null) claims["preferred_username"] = username;
        if (actor is not null) claims["act"] = new Dictionary<string, object> { ["sub"] = actor };

        var now = Clock.GetUtcNow().UtcDateTime;
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = audience,
            Claims = claims,
            TokenType = type,
            NotBefore = now.AddMinutes(-1),
            IssuedAt = now.AddMinutes(-1),
            Expires = now.Add(expiresIn ?? TimeSpan.FromMinutes(10)),
            SigningCredentials = new SigningCredentials(new ECDsaSecurityKey(_key) { KeyId = "k1" }, SecurityAlgorithms.EcdsaSha256),
        });
    }

    /// <summary>The plugin's sign-in against this provider, with its keys handed over rather than fetched.</summary>
    public Action<IServiceCollection> Wire(Action<TksAuthPeopleOptions>? configure = null) => services =>
    {
        TksAuthPeopleExtensions.AddTksAuthPeople(services, o =>
        {
            o.Issuer = Issuer;
            o.Audience = Audience;
            o.RequiredAction = Use;
            o.RefusedMessage = "This account may not use Notes.";
            configure?.Invoke(o);
        }, TksAuthPeopleOptions.DefaultSection);
        services.AddOptions<JwtBearerOptions>(TksAuthPeopleExtensions.Scheme).Configure(jwt =>
        {
            var configuration = new OpenIdConnectConfiguration { Issuer = Issuer };
            configuration.SigningKeys.Add(new ECDsaSecurityKey(ECDsa.Create(_key.ExportParameters(false))) { KeyId = "k1" });
            jwt.Configuration = configuration;
            
            // The test owns the clock the lifetime is judged by; the skew allowed is the plugin's own.
            jwt.TokenValidationParameters.LifetimeValidator = (notBefore, expires, _, parameters) =>
                (notBefore is null || notBefore.Value <= Clock.GetUtcNow().UtcDateTime + parameters.ClockSkew)
                && expires is not null && expires.Value >= Clock.GetUtcNow().UtcDateTime - parameters.ClockSkew;
        });
    };

    public void Dispose() => _key.Dispose();
}

/// <summary>A provider whose keys cannot be fetched.</summary>
internal sealed class Unreachable : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        throw new HttpRequestException("connection refused");
}

public class TksAuthPeopleTests
{
    private static HttpClient Bearer(PluginFixture fx, string? token)
    {
        var client = fx.Browser(subject: null);
        if (token is not null)
            client.DefaultRequestHeaders.Authorization = new("Bearer", token);
        return client;
    }

    private static async Task<(HttpStatusCode Status, string Body)> ToolsAsync(PluginFixture fx, string? token)
    {
        using var client = Bearer(fx, token);
        var response = await client.GetAsync("/assistant/tools");
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static DefaultHttpContext Request(PluginFixture fx, string? token, string? zone = null)
    {
        var http = new DefaultHttpContext { RequestServices = fx.PluginServices };
        if (token is not null)
            http.Request.Headers.Authorization = "Bearer " + token;
        if (zone is not null)
            http.Request.Headers["X-Time-Zone"] = zone;
        return http;
    }

    [Fact]
    public async Task A_token_of_the_provider_with_the_required_action_is_a_person_whose_principal_is_read_off_it()
    {
        using var provider = new TestProvider();
        await using var fx = await new PluginFixture(services: provider.Wire()).StartAsync();
        var token = provider.Mint(subject: "sub-1", name: "Una", actor: "cinema-tv");
        var people = fx.PluginServices.GetRequiredService<IPluginPeople>();

        var person = (await people.ResolveAsync(Request(fx, token)))!;

        person.Subject.Should().Be("sub-1");
        person.DisplayName.Should().Be("Una");
        var principal = person.Principal.Should().BeOfType<TksPrincipal>().Subject;
        principal.Subject.Should().Be("sub-1");
        principal.AccessToken.Should().Be(token);
        principal.Actions.Should().BeEquivalentTo(TestProvider.Use);
        principal.Holds(TestProvider.Use).Should().BeTrue();
        principal.Holds("notes:admin").Should().BeFalse();
        principal.Via.Should().Be("cinema-tv");
        principal.ExpiresAt.Should().Be(new DateTimeOffset(provider.ExpiresAt.UtcDateTime.AddTicks(-provider.ExpiresAt.UtcDateTime.Ticks % TimeSpan.TicksPerSecond)));
        principal.ToString().Should().NotContain(token).And.Contain("sub-1");
        (await ToolsAsync(fx, token)).Status.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("Una", null, "Una")]
    [InlineData(null, "una.m", "una.m")]
    [InlineData(null, null, "sub-1")]
    public async Task A_person_is_named_by_name_then_preferred_username_then_subject(string? name, string? username, string expected)
    {
        using var provider = new TestProvider();
        await using var fx = await new PluginFixture(services: provider.Wire()).StartAsync();
        var people = fx.PluginServices.GetRequiredService<IPluginPeople>();

        var person = await people.ResolveAsync(Request(fx, provider.Mint(subject: "sub-1", name: name, username: username)));

        person!.DisplayName.Should().Be(expected);
    }

    [Fact]
    public async Task A_request_is_checked_once_however_often_the_relay_and_the_plugin_ask()
    {
        using var provider = new TestProvider();
        await using var fx = await new PluginFixture(services: provider.Wire()).StartAsync();
        var people = fx.PluginServices.GetRequiredService<IPluginPeople>();
        var http = Request(fx, provider.Mint());

        var first = await people.ResolveAsync(http);
        var second = await people.ResolveAsync(http);

        second.Should().BeSameAs(first);
    }

    [Fact]
    public async Task A_refusal_is_remembered_for_the_request_and_thrown_each_time_it_is_asked()
    {
        using var provider = new TestProvider();
        await using var fx = await new PluginFixture(services: provider.Wire()).StartAsync();
        var people = fx.PluginServices.GetRequiredService<IPluginPeople>();
        var http = Request(fx, provider.Mint(actions: []));

        for (var i = 0; i < 2; i++)
        {
            var refused = await Assert.ThrowsAsync<PluginSignInException>(async () => await people.ResolveAsync(http));
            refused.Failure.Should().Be(PluginSignInFailure.Forbidden);
        }
    }

    [Fact]
    public async Task A_derived_principal_carries_what_the_plugin_adds_to_the_token()
    {
        using var provider = new TestProvider();
        await using var fx = await new PluginFixture(services: provider.Wire(o =>
            o.Specialise = (read, http) => new Zoned(read, http.Request.Headers["X-Time-Zone"].ToString()))).StartAsync();
        var people = fx.PluginServices.GetRequiredService<IPluginPeople>();

        var person = await people.ResolveAsync(Request(fx, provider.Mint(), zone: "Europe/Madrid"));

        var zoned = person!.Principal.Should().BeOfType<Zoned>().Subject;
        zoned.Zone.Should().Be("Europe/Madrid");
        zoned.AccessToken.Should().NotBeEmpty();
        zoned.Subject.Should().Be("u1");
    }

    private sealed class Zoned(TksPrincipal from, string zone) : TksPrincipal(from)
    {
        public string Zone { get; } = zone;
    }

    [Fact]
    public async Task No_token_and_a_token_that_is_not_the_providers_are_nobody()
    {
        using var provider = new TestProvider();
        await using var fx = await new PluginFixture(services: provider.Wire()).StartAsync();

        foreach (var token in new string?[]
        {
            null,
            "not-a-token",
            provider.Mint(audience: "another-site"),
            provider.Mint(type: "JWT"),
            provider.Mint(expiresIn: TimeSpan.FromSeconds(-40)),
        })
        {
            var (status, body) = await ToolsAsync(fx, token);
            status.Should().Be(HttpStatusCode.Unauthorized, token is null ? "no token" : token);
            body.Should().Contain("unauthorized");
        }
    }

    [Fact]
    public async Task A_token_within_the_clock_skew_of_its_expiry_still_names_its_person()
    {
        using var provider = new TestProvider();
        await using var fx = await new PluginFixture(services: provider.Wire()).StartAsync();

        (await ToolsAsync(fx, provider.Mint(expiresIn: TimeSpan.FromSeconds(-20)))).Status.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_person_without_the_required_action_is_refused_in_the_products_words()
    {
        using var provider = new TestProvider();
        await using var fx = await new PluginFixture(services: provider.Wire()).StartAsync();

        var (status, body) = await ToolsAsync(fx, provider.Mint(actions: ["notes:other"]));

        status.Should().Be(HttpStatusCode.Forbidden);
        body.Should().Contain("This account may not use Notes.").And.Contain("forbidden");
    }

    [Fact]
    public async Task A_provider_whose_keys_cannot_be_fetched_is_a_bad_gateway_and_never_a_bad_token()
    {
        using var provider = new TestProvider();
        await using var fx = await new PluginFixture(services: services =>
        {
            TksAuthPeopleExtensions.AddTksAuthPeople(services, o =>
            {
                o.Issuer = TestProvider.Issuer;
                o.Audience = TestProvider.Audience;
                o.RequiredAction = TestProvider.Use;
            }, TksAuthPeopleOptions.DefaultSection);
            services.AddOptions<JwtBearerOptions>(TksAuthPeopleExtensions.Scheme).Configure(jwt =>
            {
                jwt.BackchannelHttpHandler = new Unreachable();

                // Only the keys are in question here, not the token's lifetime.
                jwt.TokenValidationParameters.ValidateLifetime = false;
            });
        }).StartAsync();

        var (status, body) = await ToolsAsync(fx, provider.Mint());

        status.Should().Be(HttpStatusCode.BadGateway);
        body.Should().Contain("Sign-in is unavailable right now").And.Contain("upstream-unavailable");
    }

    [Fact]
    public async Task A_plugin_with_no_issuer_that_allows_none_admits_nobody()
    {
        using var provider = new TestProvider();
        await using var fx = await new PluginFixture(services: provider.Wire(o => { o.Issuer = ""; o.IssuerRequired = false; })).StartAsync();

        (await ToolsAsync(fx, provider.Mint())).Status.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public void The_providers_settings_are_read_from_the_section_over_the_products_defaults()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Sessions:Issuer"] = "https://id.example",
            ["Sessions:Audience"] = "cluster",
        }).Build());
        TksAuthPeopleExtensions.AddTksAuthPeople(services, o => { o.Audience = "default"; o.RequiredAction = "x"; }, "Sessions");
        using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<IOptions<TksAuthPeopleOptions>>().Value;

        options.Issuer.Should().Be("https://id.example");
        options.Audience.Should().Be("cluster");
        options.ActionsClaim.Should().Be("tks_actions");
    }

    [Fact]
    public void A_missing_issuer_fails_validation_unless_the_plugin_allows_none()
    {
        static IOptions<TksAuthPeopleOptions> Built(Action<TksAuthPeopleOptions> configure)
        {
            var services = new ServiceCollection();
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
            TksAuthPeopleExtensions.AddTksAuthPeople(services, configure, "Oidc");
            return services.BuildServiceProvider().GetRequiredService<IOptions<TksAuthPeopleOptions>>();
        }

        var required = Built(o => o.Audience = "a");
        var optional = Built(o => { o.Audience = "a"; o.IssuerRequired = false; });

        required.Invoking(r => _ = r.Value).Should().Throw<OptionsValidationException>().WithMessage("*Oidc:Issuer*");
        optional.Value.Issuer.Should().BeEmpty();
    }
}
