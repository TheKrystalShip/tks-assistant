using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>
/// The identity provider a plugin admits people from, and what it asks of them. The plugin signs nobody
/// in: it checks each access token against the provider's keys and takes the person from it.
/// </summary>
public sealed class TksAuthPeopleOptions
{
    /// <summary>The configuration section the provider's settings are read from by default.</summary>
    public const string DefaultSection = "Oidc";

    /// <summary>The provider's issuer, exactly as its tokens carry it in <c>iss</c>; discovery is read from under it. Read from <c>Issuer</c> in the section.</summary>
    public string Issuer { get; set; } = "";

    /// <summary>The audience the product's tokens are minted for; a token for any other is refused. The value set here is the default, and <c>Audience</c> in the section overrides it.</summary>
    public string Audience { get; set; } = "";

    /// <summary>The claim listing the actions a person holds. The value set here is the default, and <c>ActionsClaim</c> in the section overrides it.</summary>
    public string ActionsClaim { get; set; } = "tks_actions";

    /// <summary>
    /// The action a person must hold to use the assistant at all. A person signed in without it is refused
    /// (<c>403</c>) with <see cref="RefusedMessage"/>. Null asks nothing of a signed-in person.
    /// </summary>
    public string? RequiredAction { get; set; }

    /// <summary>The sentence a person signed in without <see cref="RequiredAction"/> reads.</summary>
    public string RefusedMessage { get; set; } = "You may not use the assistant.";

    /// <summary>The sentence read when the provider cannot be asked who is calling (<c>502</c>).</summary>
    public string UnavailableMessage { get; set; } = "Sign-in is unavailable right now. Try again in a moment.";

    /// <summary>
    /// Whether the person's time zone is read off the <c>X-Time-Zone</c> header into
    /// <see cref="TksPrincipal.TimeZone"/>. A zone this host does not know is no zone.
    /// </summary>
    public bool ReadTimeZone { get; set; } = true;

    /// <summary>
    /// Whether a missing issuer stops the plugin from starting. A plugin that sets this false and has no
    /// issuer admits nobody, which it says in its own log.
    /// </summary>
    public bool IssuerRequired { get; set; } = true;

    /// <summary>
    /// The client id of the plugin's assistant at the provider: a confidential client registered as its application's
    /// assistant, which holds a session for each person so the plugin acts for them after the token their turn started
    /// with runs out (<c>systems/identity/sessions.md</c>). Read from <c>AssistantClientId</c> in the section. Blank holds
    /// none, and a call runs with the turn's token.
    /// </summary>
    public string AssistantClientId { get; set; } = "";

    /// <summary>The assistant client's secret. Read from <c>AssistantClientSecret</c> in the section, which a host sets from its secrets.</summary>
    public string AssistantClientSecret { get; set; } = "";

    /// <summary>
    /// The file the assistant's sessions are kept in, written mode 0600, so they outlive a restart. Read from
    /// <c>CredentialStore</c> in the section. Blank holds them in memory.
    /// </summary>
    public string CredentialStore { get; set; } = "";

    /// <summary>How old the session held for a person may be before their next turn takes a new one with their token.</summary>
    public TimeSpan CredentialRenewal { get; set; } = TimeSpan.FromDays(1);

    /// <summary>
    /// Turns the principal read off the token into the plugin's own, when it carries more than the token
    /// holds (the person's time zone off a header). The result must derive from <see cref="TksPrincipal"/>
    /// and be built from the one it is given. Called once per request.
    /// </summary>
    public Func<TksPrincipal, HttpContext, TksPrincipal>? Specialise { get; set; }
}

public static class TksAuthPeopleExtensions
{
    /// <summary>The authentication scheme the plugin's tokens are checked under.</summary>
    public const string Scheme = "tks-auth";

    /// <summary>
    /// Registers the plugin's sign-in: the access tokens of the organization's identity provider, checked
    /// against the issuer's keys (ES256, typed <c>at+jwt</c>, 30 seconds of clock skew), the person read
    /// into a <see cref="TksPrincipal"/> and kept for the request. A request with no token, or one that
    /// is not the provider's, is nobody (<c>401</c>); a token without
    /// <see cref="TksAuthPeopleOptions.RequiredAction"/> is somebody who may not use the assistant
    /// (<c>403</c>); a provider whose keys cannot be fetched cannot vouch for anyone (<c>502</c>).
    /// </summary>
    /// <param name="plugin">The plugin being built.</param>
    /// <param name="configure">Sets the product's defaults; the configuration section overrides issuer, audience and actions claim.</param>
    /// <param name="section">The configuration section the provider's settings are read from.</param>
    public static IAssistantPluginBuilder AddTksAuthPeople(
        this IAssistantPluginBuilder plugin, Action<TksAuthPeopleOptions> configure, string section = TksAuthPeopleOptions.DefaultSection)
    {
        AddTksAuthPeople(plugin.Services, configure, section);
        return plugin;
    }

    internal static void AddTksAuthPeople(IServiceCollection services, Action<TksAuthPeopleOptions> configure, string section)
    {
        // Read key by key: the configuration binder reflects over the options type, which an AOT plugin cannot.
        services.AddOptions<TksAuthPeopleOptions>()
            .Configure(configure)
            .Configure<IConfiguration>((o, configuration) =>
            {
                var read = configuration.GetSection(section);
                o.Issuer = read[nameof(TksAuthPeopleOptions.Issuer)] ?? o.Issuer;
                o.Audience = read[nameof(TksAuthPeopleOptions.Audience)] ?? o.Audience;
                o.ActionsClaim = read[nameof(TksAuthPeopleOptions.ActionsClaim)] ?? o.ActionsClaim;
                o.AssistantClientId = read[nameof(TksAuthPeopleOptions.AssistantClientId)] ?? o.AssistantClientId;
                o.AssistantClientSecret = read[nameof(TksAuthPeopleOptions.AssistantClientSecret)] ?? o.AssistantClientSecret;
                o.CredentialStore = read[nameof(TksAuthPeopleOptions.CredentialStore)] ?? o.CredentialStore;
            })
            .Validate(
                o => o.Issuer.Length == 0 ? !o.IssuerRequired : Uri.TryCreate(o.Issuer, UriKind.Absolute, out _),
                $"{section}:Issuer must be the identity provider's issuer, an absolute address.")
            .Validate(o => o.Audience.Length > 0, $"{section}:Audience must name the audience the product's tokens are minted for.")
            .Validate(o => o.ActionsClaim.Length > 0, $"{section}:ActionsClaim must name the claim listing a person's actions.")
            .ValidateOnStart();

        services.AddAuthentication().AddJwtBearer(Scheme, _ => { });
        services.AddOptions<JwtBearerOptions>(Scheme).Configure<IOptions<TksAuthPeopleOptions>>((jwt, options) => Configure(jwt, options.Value));

        // A plugin that names its assistant client holds a session for each person, kept beside its state.
        services.AddHttpClient(nameof(TksAuthCredentials));
        services.RemoveAll<IPersonCredentials>();
        services.AddSingleton<IPersonCredentials>(provider =>
        {
            var credentials = new TksAuthCredentials(
                provider.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(TksAuthCredentials)),
                provider.GetRequiredService<IOptions<TksAuthPeopleOptions>>(),
                provider.GetService<TimeProvider>() ?? TimeProvider.System,
                provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<TksAuthCredentials>>());
            return credentials.Active ? credentials : new NoPersonCredentials();
        });

        services.RemoveAll<IPluginPeople>();
        services.AddSingleton<IPluginPeople>(provider => new TksAuthPeople(provider.GetRequiredService<IOptions<TksAuthPeopleOptions>>().Value));
    }

    private static void Configure(JwtBearerOptions jwt, TksAuthPeopleOptions options)
    {
        jwt.Authority = options.Issuer.TrimEnd('/');
        jwt.RequireHttpsMetadata = options.Issuer.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        jwt.MapInboundClaims = false;
        jwt.TokenValidationParameters = new TokenValidationParameters
        {
            ValidIssuer = options.Issuer,
            ValidAudience = options.Audience,
            ValidAlgorithms = [SecurityAlgorithms.EcdsaSha256],

            // RFC 9068: an access token says it is one, which no id token does.
            ValidTypes = ["at+jwt"],
            RequireExpirationTime = true,
            RequireSignedTokens = true,

            // The token lives minutes; the framework's own skew of five would double that.
            ClockSkew = TimeSpan.FromSeconds(30),
            NameClaimType = "name",
            AuthenticationType = Scheme,
        };
    }
}

/// <summary>The sign-in <c>AddTksAuthPeople</c> registers.</summary>
internal sealed class TksAuthPeople(TksAuthPeopleOptions options) : IPluginPeople
{
    private const string Bearer = "Bearer ";
    private const string OutcomeKey = "tks-auth.person";

    /// <summary>What a request's sign-in came to, kept so the request asks the provider once.</summary>
    private sealed record Outcome(PluginPerson? Person, PluginSignInException? Refusal);

    public async ValueTask<PluginPerson?> ResolveAsync(HttpContext http)
    {
        if (http.Items[OutcomeKey] is not Outcome outcome)
            http.Items[OutcomeKey] = outcome = await ResolveCoreAsync(http);

        return outcome.Refusal is { } refusal ? throw refusal : outcome.Person;
    }

    private async Task<Outcome> ResolveCoreAsync(HttpContext http)
    {
        if (options.Issuer.Length == 0)
            return new Outcome(null, null);

        var header = http.Request.Headers.Authorization.ToString();
        if (!header.StartsWith(Bearer, StringComparison.OrdinalIgnoreCase))
            return new Outcome(null, null);

        var result = await http.AuthenticateAsync(TksAuthPeopleExtensions.Scheme);
        if (!result.Succeeded)
            return Unreachable(result.Failure)
                ? new Outcome(null, PluginSignInException.UpstreamUnavailable(options.UnavailableMessage))
                : new Outcome(null, null);

        var identity = result.Principal?.Identities.FirstOrDefault(i => i.IsAuthenticated);
        if (identity is null || TksPrincipal.Read(
                identity, options.ActionsClaim, header[Bearer.Length..].Trim(),
                options.ReadTimeZone ? TksPrincipal.ZoneNamed(http.Request.Headers[TksPrincipal.TimeZoneHeader].ToString()) : null) is not { } read)
            return new Outcome(null, null);

        var principal = options.Specialise?.Invoke(read, http) ?? read;
        if (options.RequiredAction is { } required && !principal.Holds(required))
            return new Outcome(null, PluginSignInException.Forbidden(options.RefusedMessage));

        return new Outcome(new PluginPerson(principal.Subject, principal.DisplayName, principal), null);
    }

    // A token that cannot be checked because the provider cannot be asked is not a bad token. IDX10500 is
    // the library saying it holds no keys at all, which a provider whose key set could not be fetched
    // leaves it with.
    private static bool Unreachable(Exception? failure) => failure switch
    {
        null => false,
        AggregateException aggregate => aggregate.InnerExceptions.Any(Unreachable),
        InvalidOperationException or HttpRequestException or IOException => true,
        _ => failure.Message.StartsWith("IDX10500", StringComparison.Ordinal) || Unreachable(failure.InnerException),
    };
}
