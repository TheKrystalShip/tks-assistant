using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

using TheKrystalShip.Auth.Sessions.Testing;

namespace TheKrystalShip.Agent.Mcp.Testing;

/// <summary>
/// A product's server running in-process, trusting a fake issuer and keeping time by a fake clock, with the tokens
/// and clients a test needs to call it as the harness does.
/// </summary>
/// <typeparam name="TEntryPoint">A type of the product's server assembly, its <c>Program</c>.</typeparam>
public sealed class AgentMcpHost<TEntryPoint> : IDisposable
    where TEntryPoint : class
{
    /// <summary>The section the session options bind from unless the product names another.</summary>
    public const string DefaultSessionsSection = "Sessions";

    private const string StateKey = "AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8=";

    private readonly WebApplicationFactory<TEntryPoint> _factory;
    private readonly string _subject;
    private readonly IReadOnlyList<string> _actions;
    private readonly string _application;

    /// <summary>The action that opens a product's agent to a person.</summary>
    public static string UseActionOf(string application) => $"{application}:assistant.use";

    /// <param name="audience">The audience the product's tokens are minted for.</param>
    /// <param name="application">The product's application id: its <c>assistant.use</c> action is on every person's token the host mints.</param>
    /// <param name="subject">The person the calls run as.</param>
    /// <param name="actions">The actions the person's token lists.</param>
    /// <param name="configureServices">Adds to the server's services before it starts.</param>
    /// <param name="sessionsSection">The configuration section the product's session options (<c>Issuer</c>, <c>Audience</c>) bind from.</param>
    public AgentMcpHost(
        string audience, string application, string subject, IReadOnlyList<string> actions,
        Action<IServiceCollection>? configureServices = null, string sessionsSection = DefaultSessionsSection)
    {
        _subject = subject;
        _application = application;
        _actions = [.. actions, UseActionOf(application)];
        Issuer = new TestIssuer(audience);
        _factory = new WebApplicationFactory<TEntryPoint>().WithWebHostBuilder(host =>
        {
            host.UseSetting(sessionsSection + ":Issuer", Issuer.Issuer);
            host.UseSetting(sessionsSection + ":Audience", audience);
            host.UseSetting(AgentMcpOptions.Section + ":StateKey", StateKey);
            host.ConfigureTestServices(services =>
            {
                Issuer.UseTestIssuer(services);
                services.AddSingleton<TimeProvider>(Time);
                configureServices?.Invoke(services);
            });
        });
    }

    /// <summary>The fake issuer whose keys the server trusts.</summary>
    public TestIssuer Issuer { get; }

    /// <summary>The server's clock.</summary>
    public FakeTimeProvider Time => _time;

    private readonly ObservedClock _time = new(new DateTimeOffset(2026, 7, 28, 9, 0, 0, TimeSpan.Zero));

    /// <summary>Completes once the server has a timer armed that fires <paramref name="due"/> from the moment it was armed.</summary>
    public Task TimerArmedAsync(TimeSpan due) => _time.ArmedAsync(due);

    /// <summary>The running server's services.</summary>
    public IServiceProvider Services => _factory.Services;

    /// <summary>A person's token: the person, the assistant as actor, and the person's actions.</summary>
    public string PersonToken(string? subject = null, TimeSpan? lifetime = null) =>
        Issuer.Mint(subject ?? _subject, actions: _actions, actor: AgentMcpOptions.DefaultAssistantClientId, lifetime: lifetime);

    /// <summary>A person's token listing <paramref name="actions"/>, for a call as someone who holds less than the usual person.</summary>
    public string PersonToken(string subject, IReadOnlyList<string> actions) =>
        Issuer.Mint(subject, actions: [.. actions, UseActionOf(_application)], actor: AgentMcpOptions.DefaultAssistantClientId);

    /// <summary>A person's token that does not list the product's <c>assistant.use</c> action, as the identity provider never mints.</summary>
    public string PersonTokenWithoutUse(string? subject = null) =>
        Issuer.Mint(subject ?? _subject, actions: [.. _actions.Where(a => a != UseActionOf(_application))], actor: AgentMcpOptions.DefaultAssistantClientId);

    /// <summary>The assistant's own token: no person, the assistant client's credentials.</summary>
    public string AssistantToken() =>
        Issuer.Mint(
            AgentMcpOptions.DefaultAssistantClientId, clientId: AgentMcpOptions.DefaultAssistantClientId,
            claims: new Dictionary<string, string> { ["tks_principal"] = "client" });

    /// <summary>An HTTP client to the server, through <paramref name="handlers"/>.</summary>
    public HttpClient Http(params DelegatingHandler[] handlers) => _factory.CreateDefaultClient(handlers);

    /// <summary>A fake harness holding the person's token.</summary>
    public Task<HarnessClient> ConnectPersonAsync(ElicitationScript? script = null, params DelegatingHandler[] handlers) =>
        HarnessClient.ConnectAsync(Http(handlers), PersonToken(), script);

    /// <summary>A fake harness holding a person's token that lasts <paramref name="lifetime"/> on the server's clock.</summary>
    public Task<HarnessClient> ConnectPersonAsync(TimeSpan lifetime) =>
        HarnessClient.ConnectAsync(Http([]), PersonToken(lifetime: lifetime), null);

    /// <summary>A fake harness holding the assistant's own token.</summary>
    public Task<HarnessClient> ConnectAssistantAsync() => HarnessClient.ConnectAsync(Http(), AssistantToken());

    public void Dispose() => _factory.Dispose();
}
