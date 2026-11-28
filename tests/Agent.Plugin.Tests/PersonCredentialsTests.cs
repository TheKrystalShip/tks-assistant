using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using TheKrystalShip.Testing;

namespace TheKrystalShip.Agent.Plugin.Tests;

/// <summary>
/// The session a plugin's assistant holds for a person at the identity provider: taken with the person's token when
/// their turn starts, renewed into a token for a call once the turn's own runs out, and kept in a file of its own.
/// </summary>
public sealed class PersonCredentialsTests : IDisposable
{
    private const string Client = "notes-assistant";

    private readonly TestProvider _provider = new();
    private readonly string _store = Path.Combine(Path.GetTempPath(), "credentials-" + Guid.NewGuid().ToString("N") + ".json");

    public void Dispose()
    {
        _provider.Dispose();
        File.Delete(_store);
    }

    /// <summary>The provider's token endpoint as the assistant reaches it: what it was asked, and what it answers.</summary>
    private sealed class FakeTokenEndpoint(TestProvider provider) : HttpMessageHandler
    {
        public ConcurrentQueue<Dictionary<string, string>> Asked { get; } = new();

        public HttpStatusCode RefreshStatus { get; set; } = HttpStatusCode.OK;

        public string RefreshError { get; set; } = "invalid_grant";

        private int _rotation;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/.well-known/openid-configuration", StringComparison.Ordinal))
                return Json(new FakeDiscovery(TestProvider.Issuer + "/token"), CredentialTestJson.Default.FakeDiscovery);

            var form = (await request.Content!.ReadAsStringAsync(cancellationToken)).Split('&')
                .Select(p => p.Split('=', 2)).ToDictionary(p => Uri.UnescapeDataString(p[0]), p => Uri.UnescapeDataString(p[1]));
            Asked.Enqueue(form);
            if (form["grant_type"] == "refresh_token" && RefreshStatus != HttpStatusCode.OK)
            {
                return RefreshStatus == HttpStatusCode.BadRequest
                    ? Json(new FakeError(RefreshError), CredentialTestJson.Default.FakeError, RefreshStatus)
                    : new HttpResponseMessage(RefreshStatus) { Content = new StringContent("unavailable") };
            }

            return form["grant_type"] == "refresh_token"
                ? Json(new FakeTokens(provider.Mint(actor: Client), "refresh-" + Interlocked.Increment(ref _rotation), null), CredentialTestJson.Default.FakeTokens)
                : Json(new FakeTokens("refresh-0", null, "urn:ietf:params:oauth:token-type:refresh_token"), CredentialTestJson.Default.FakeTokens);
        }

        private static HttpResponseMessage Json<T>(T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(JsonSerializer.Serialize(value, type), Encoding.UTF8, "application/json") };

        public int Count(string grant) => Asked.Count(a => a["grant_type"].EndsWith(grant, StringComparison.Ordinal));
    }

    private TksAuthCredentials Credentials(FakeTokenEndpoint endpoint, string? store = null) => new(
        new HttpClient(endpoint),
        Options.Create(new TksAuthPeopleOptions
        {
            Issuer = TestProvider.Issuer,
            Audience = TestProvider.Audience,
            AssistantClientId = Client,
            AssistantClientSecret = "secret",
            CredentialStore = store ?? _store,
        }),
        _provider.Clock,
        NullLogger<TksAuthCredentials>.Instance);

    /// <summary>A person whose turn's token runs out in <paramref name="left"/>.</summary>
    private PluginPerson Person(TimeSpan left)
    {
        var token = _provider.Mint(expiresIn: left);
        var principal = new TksPrincipal("u1", "Una", token, new HashSet<string> { TestProvider.Use }, expiresAt: _provider.Clock.GetUtcNow() + left, timeZone: "Europe/Madrid");
        return new PluginPerson("u1", "Una", principal);
    }

    private static async Task TakenAsync(FakeTokenEndpoint endpoint, int count = 1) =>
        await Eventually.Holds(() => endpoint.Count("token-exchange") == count, "the assistant asked for its session");

    [Fact]
    public async Task A_person_whose_token_runs_out_is_renewed_from_the_session_taken_with_it_and_named_as_the_assistants()
    {
        var endpoint = new FakeTokenEndpoint(_provider);
        var credentials = Credentials(endpoint);
        var person = Person(TimeSpan.FromMinutes(15));

        credentials.Started(person);
        await TakenAsync(endpoint);
        var exchange = endpoint.Asked.Single();
        exchange["subject_token"].Should().Be(((TksPrincipal)person.Principal!).AccessToken);
        exchange["requested_token_type"].Should().Be("urn:ietf:params:oauth:token-type:refresh_token");

        _provider.Clock.Advance(TimeSpan.FromMinutes(14.5));
        var renewed = await credentials.CurrentAsync(person, CancellationToken.None);

        var principal = (TksPrincipal)renewed.Principal!;
        principal.AccessToken.Should().NotBe(((TksPrincipal)person.Principal!).AccessToken);
        principal.Via.Should().Be(Client);
        principal.Subject.Should().Be("u1");
        principal.TimeZone.Should().Be("Europe/Madrid");
        endpoint.Asked.Last()["refresh_token"].Should().Be("refresh-0");
        File.ReadAllText(_store).Should().Contain("refresh-1");
        File.GetUnixFileMode(_store).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    [Fact]
    public async Task A_token_with_time_left_is_used_as_it_is()
    {
        var endpoint = new FakeTokenEndpoint(_provider);
        var credentials = Credentials(endpoint);
        var person = Person(TimeSpan.FromMinutes(15));
        credentials.Started(person);
        await TakenAsync(endpoint);

        (await credentials.CurrentAsync(person, CancellationToken.None)).Should().BeSameAs(person);
        endpoint.Count("refresh_token").Should().Be(0);
    }

    [Fact]
    public async Task A_session_the_provider_ended_is_forgotten_and_one_it_could_not_renew_is_kept()
    {
        var endpoint = new FakeTokenEndpoint(_provider) { RefreshStatus = HttpStatusCode.ServiceUnavailable };
        var credentials = Credentials(endpoint);
        var person = Person(TimeSpan.FromSeconds(30));
        credentials.Started(person);
        await TakenAsync(endpoint);

        (await credentials.CurrentAsync(person, CancellationToken.None)).Should().BeSameAs(person);
        File.ReadAllText(_store).Should().Contain("refresh-0");

        endpoint.RefreshStatus = HttpStatusCode.BadRequest;
        (await credentials.CurrentAsync(person, CancellationToken.None)).Should().BeSameAs(person);
        File.ReadAllText(_store).Should().NotContain("refresh-0");

        (await credentials.CurrentAsync(person, CancellationToken.None)).Should().BeSameAs(person);
        endpoint.Count("refresh_token").Should().Be(2);
    }

    [Fact]
    public async Task A_session_is_taken_again_only_once_it_is_older_than_the_renewal()
    {
        var endpoint = new FakeTokenEndpoint(_provider);
        var credentials = Credentials(endpoint);
        credentials.Started(Person(TimeSpan.FromMinutes(15)));
        await TakenAsync(endpoint);

        credentials.Started(Person(TimeSpan.FromMinutes(15)));
        _provider.Clock.Advance(TimeSpan.FromHours(25));
        credentials.Started(Person(TimeSpan.FromMinutes(15)));

        await TakenAsync(endpoint, count: 2);
    }

    [Fact]
    public async Task A_plugin_started_again_renews_from_the_session_it_kept()
    {
        var endpoint = new FakeTokenEndpoint(_provider);
        Credentials(endpoint).Started(Person(TimeSpan.FromMinutes(15)));
        await TakenAsync(endpoint);
        await Eventually.Holds(() => File.Exists(_store), "the session is kept");

        var restarted = Credentials(endpoint);
        var renewed = await restarted.CurrentAsync(Person(TimeSpan.FromSeconds(10)), CancellationToken.None);

        ((TksPrincipal)renewed.Principal!).Via.Should().Be(Client);
        endpoint.Asked.Last()["refresh_token"].Should().Be("refresh-0");
    }

    [Fact]
    public async Task A_token_that_already_acts_for_the_person_takes_no_session()
    {
        var endpoint = new FakeTokenEndpoint(_provider);
        var credentials = Credentials(endpoint);
        var acting = new PluginPerson("u1", "Una", new TksPrincipal("u1", "Una", _provider.Mint(actor: "bot"), new HashSet<string>(), via: "bot"));

        credentials.Started(acting);
        credentials.Started(Person(TimeSpan.FromMinutes(15)));

        await TakenAsync(endpoint);
        endpoint.Asked.Single()["subject_token"].Should().NotBe(((TksPrincipal)acting.Principal!).AccessToken);
    }
}

internal sealed record FakeDiscovery([property: JsonPropertyName("token_endpoint")] string TokenEndpoint);

internal sealed record FakeTokens(
    [property: JsonPropertyName("access_token")] string AccessToken,
    [property: JsonPropertyName("refresh_token")] string? RefreshToken,
    [property: JsonPropertyName("issued_token_type")] string? IssuedTokenType);

internal sealed record FakeError([property: JsonPropertyName("error")] string Error);

[JsonSerializable(typeof(FakeDiscovery))]
[JsonSerializable(typeof(FakeTokens))]
[JsonSerializable(typeof(FakeError))]
internal sealed partial class CredentialTestJson : JsonSerializerContext;
