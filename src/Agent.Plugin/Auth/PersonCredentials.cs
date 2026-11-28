using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>
/// What a plugin holds to act for a person while they are away: a session the identity provider keeps for the plugin's
/// assistant, from which each tool call's access token is minted when the one the turn started with runs out.
/// </summary>
internal interface IPersonCredentials
{
    /// <summary>A person's turn started with their own token: the assistant takes or renews its session for them.</summary>
    void Started(PluginPerson person);

    /// <summary>The person to run a call as: <paramref name="person"/>, or the same person with a fresh token.</summary>
    ValueTask<PluginPerson> CurrentAsync(PluginPerson person, CancellationToken cancellationToken);

    /// <summary>
    /// The person <paramref name="subject"/> to act as for work no request of theirs is carrying (a turn read again, a
    /// turn resumed): with a token renewed from the assistant's session for them; null when the plugin needs one and
    /// holds none.
    /// </summary>
    ValueTask<PluginPerson?> HeldAsync(string subject, string displayName, CancellationToken cancellationToken);
}

/// <summary>
/// A plugin whose people carry no token (they are who the plugin says): every call runs as the turn's person, and a
/// person is acted for by their subject and name alone.
/// </summary>
internal sealed class NoPersonCredentials : IPersonCredentials
{
    public void Started(PluginPerson person)
    {
    }

    public ValueTask<PluginPerson> CurrentAsync(PluginPerson person, CancellationToken cancellationToken) => ValueTask.FromResult(person);

    public ValueTask<PluginPerson?> HeldAsync(string subject, string displayName, CancellationToken cancellationToken) =>
        ValueTask.FromResult<PluginPerson?>(new PluginPerson(subject, displayName));
}

/// <summary>
/// A plugin that signs people in with the identity provider and names no assistant client: every call runs with the
/// token its turn started with, and work no request carries cannot act for anyone.
/// </summary>
internal sealed class NoHeldCredentials : IPersonCredentials
{
    public void Started(PluginPerson person)
    {
    }

    public ValueTask<PluginPerson> CurrentAsync(PluginPerson person, CancellationToken cancellationToken) => ValueTask.FromResult(person);

    public ValueTask<PluginPerson?> HeldAsync(string subject, string displayName, CancellationToken cancellationToken) =>
        ValueTask.FromResult<PluginPerson?>(null);
}

/// <summary>
/// The assistant's sessions at the organization's identity provider, one per person (<c>systems/identity/sessions.md</c>).
/// </summary>
/// <remarks>
/// <para>
/// <b>Taken with the person's own token.</b> When a person's turn starts, the plugin's assistant client exchanges their
/// access token for a session of its own (RFC 8693, a refresh token), unless it holds one taken within
/// <see cref="TksAuthPeopleOptions.CredentialRenewal"/>. The provider lists it among the person's sessions, ends it when
/// they end it or sign out everywhere, and keeps one per person: a newer exchange ends the one before.
/// </para>
/// <para>
/// <b>Used only when the turn's token runs out.</b> A call whose person's token expires within a minute runs with a
/// token the session is renewed into, which names the assistant in <c>act</c>. Renewing rotates the refresh token, so
/// one person's renewals run one at a time and each new refresh token is kept before it is used.
/// </para>
/// <para>
/// <b>Kept in one file</b> (<see cref="TksAuthPeopleOptions.CredentialStore"/>), mode 0600, rewritten whole; with no
/// file named, sessions are held in memory and a restart takes them again from each person's next turn.
/// </para>
/// </remarks>
internal sealed class TksAuthCredentials : IPersonCredentials
{
    private const string GrantType = "urn:ietf:params:oauth:grant-type:token-exchange";
    private const string AccessTokenType = "urn:ietf:params:oauth:token-type:access_token";
    private const string RefreshTokenType = "urn:ietf:params:oauth:token-type:refresh_token";
    private static readonly TimeSpan Margin = TimeSpan.FromMinutes(1);

    private readonly HttpClient _http;
    private readonly TksAuthPeopleOptions _options;
    private readonly TimeProvider _clock;
    private readonly ILogger<TksAuthCredentials> _logger;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);
    private readonly Lock _storeGate = new();
    private readonly Dictionary<string, HeldCredential> _held;
    private string? _tokenEndpoint;

    public TksAuthCredentials(HttpClient http, IOptions<TksAuthPeopleOptions> options, TimeProvider clock, ILogger<TksAuthCredentials> logger)
    {
        _http = http;
        _options = options.Value;
        _clock = clock;
        _logger = logger;
        _held = Load();
    }

    /// <summary>Whether the plugin has an assistant client to hold sessions with.</summary>
    public bool Active => _options.AssistantClientId.Length > 0 && _options.AssistantClientSecret.Length > 0 && _options.Issuer.Length > 0;

    public void Started(PluginPerson person)
    {
        if (!Active || person.Principal is not TksPrincipal principal || principal.Via is not null)
            return;
        lock (_storeGate)
            if (_held.TryGetValue(principal.Subject, out var held) && _clock.GetUtcNow() - held.TakenAt < _options.CredentialRenewal)
                return;

        _ = Task.Run(() => TakeAsync(principal));
    }

    public async ValueTask<PluginPerson> CurrentAsync(PluginPerson person, CancellationToken cancellationToken)
    {
        if (!Active || person.Principal is not TksPrincipal principal || principal.ExpiresAt - _clock.GetUtcNow() > Margin)
            return person;

        return await RenewAsync(principal.Subject, principal.TimeZone, cancellationToken) is { } renewed
            ? person with { Principal = renewed }
            : person;
    }

    public async ValueTask<PluginPerson?> HeldAsync(string subject, string displayName, CancellationToken cancellationToken) =>
        Active && await RenewAsync(subject, timeZone: null, cancellationToken) is { } renewed
            ? new PluginPerson(renewed.Subject, renewed.DisplayName, renewed)
            : null;

    /// <summary>A token for <paramref name="subject"/> with time left, from the session held for them; null when none is held.</summary>
    private async Task<TksPrincipal?> RenewAsync(string subject, string? timeZone, CancellationToken cancellationToken)
    {
        var gate = _gates.GetOrAdd(subject, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            HeldCredential? held;
            lock (_storeGate)
                held = _held.GetValueOrDefault(subject);
            if (held is null)
                return null;

            // A call before this one renewed it already.
            if (held.Access is { } access && held.AccessExpiresAt - _clock.GetUtcNow() > Margin
                && PrincipalOf(access, timeZone) is { } current)
                return current;

            (TokenAnswer? answer, string? refused) = await PostAsync(new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = held.RefreshToken,
            }, cancellationToken);
            if (answer is not { AccessToken: { } token, RefreshToken: { } rotated })
            {
                // Ended at the provider (the person ended it, signed out everywhere, or it ran out): gone until their next
                // turn. Anything else (the provider down, the network) leaves it held for the next call.
                if (refused == "invalid_grant")
                {
                    _logger.LogInformation("The assistant's session for {Subject} has ended; their next turn takes another", subject);
                    Forget(subject);
                }

                return null;
            }

            if (PrincipalOf(token, timeZone) is not { } renewed)
                return null;
            Keep(subject, held with { RefreshToken = rotated, Access = token, AccessExpiresAt = renewed.ExpiresAt });
            return renewed;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task TakeAsync(TksPrincipal principal)
    {
        try
        {
            (TokenAnswer? answer, _) = await PostAsync(new Dictionary<string, string>
            {
                ["grant_type"] = GrantType,
                ["subject_token"] = principal.AccessToken,
                ["subject_token_type"] = AccessTokenType,
                ["requested_token_type"] = RefreshTokenType,
            }, CancellationToken.None);
            if (answer is not { AccessToken: { } refresh, IssuedTokenType: RefreshTokenType })
            {
                _logger.LogWarning("The identity provider did not give the assistant a session for {Subject}", principal.Subject);
                return;
            }

            Keep(principal.Subject, new HeldCredential(refresh, _clock.GetUtcNow(), null, default));
        }
        catch (IOException ex)
        {
            _logger.LogWarning("Could not keep the assistant's session for {Subject}: {Reason}", principal.Subject, ex.Message);
        }
    }

    /// <summary>
    /// A request at the provider's token endpoint as the assistant client: its answer, or the OAuth error it refused with
    /// (null when it could not be asked or said nothing readable).
    /// </summary>
    private async Task<(TokenAnswer? Answer, string? Refused)> PostAsync(Dictionary<string, string> form, CancellationToken cancellationToken)
    {
        try
        {
            _tokenEndpoint ??= await TokenEndpointAsync(cancellationToken);
            using var request = new HttpRequestMessage(HttpMethod.Post, _tokenEndpoint) { Content = new FormUrlEncodedContent(form) };
            var pair = Uri.EscapeDataString(_options.AssistantClientId) + ":" + Uri.EscapeDataString(_options.AssistantClientSecret);
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(pair)));
            using var response = await _http.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (response.IsSuccessStatusCode)
                return (JsonSerializer.Deserialize(body, CredentialJson.Default.TokenAnswer), null);

            var refusal = (int)response.StatusCode is >= 400 and < 500 ? JsonSerializer.Deserialize(body, CredentialJson.Default.TokenRefusal) : null;
            _logger.LogInformation("The identity provider refused the assistant ({Status}): {Error} {Description}",
                (int)response.StatusCode, refusal?.Error, refusal?.Description);
            return (null, refusal?.Error);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException
            || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            _logger.LogWarning("The identity provider could not be asked for the assistant: {Reason}", ex.Message);
            return (null, null);
        }
    }

    private async Task<string> TokenEndpointAsync(CancellationToken cancellationToken)
    {
        var discovery = _options.Issuer.TrimEnd('/') + "/.well-known/openid-configuration";
        var document = JsonSerializer.Deserialize(await _http.GetStringAsync(discovery, cancellationToken), CredentialJson.Default.Discovery);
        return document?.TokenEndpoint ?? throw new HttpRequestException("The identity provider's discovery names no token endpoint.");
    }

    /// <summary>
    /// The person a token the provider just issued to the assistant names. It came over the provider's own connection
    /// as the answer to the assistant's request, so it is read, not validated again here; the API it is sent to validates it.
    /// </summary>
    private TksPrincipal? PrincipalOf(string token, string? timeZone)
    {
        try
        {
            var jwt = new JsonWebToken(token);
            return TksPrincipal.Read(new ClaimsIdentity(jwt.Claims, TksAuthPeopleExtensions.Scheme), _options.ActionsClaim, token, timeZone);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private void Keep(string subject, HeldCredential credential)
    {
        lock (_storeGate)
        {
            _held[subject] = credential;
            Save();
        }
    }

    private void Forget(string subject)
    {
        lock (_storeGate)
        {
            if (_held.Remove(subject))
                Save();
        }
    }

    private Dictionary<string, HeldCredential> Load()
    {
        var path = _options.CredentialStore;
        if (path.Length == 0 || !File.Exists(path))
            return new Dictionary<string, HeldCredential>(StringComparer.Ordinal);
        try
        {
            var file = JsonSerializer.Deserialize(File.ReadAllText(path), CredentialJson.Default.CredentialFile);
            return new Dictionary<string, HeldCredential>(
                (file?.People ?? []).Select(p => KeyValuePair.Create(p.Subject, new HeldCredential(p.RefreshToken, p.TakenAt, null, default))),
                StringComparer.Ordinal);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning("The assistant's sessions in {Path} cannot be read ({Reason}); each person's next turn takes another", path, ex.Message);
            return new Dictionary<string, HeldCredential>(StringComparer.Ordinal);
        }
    }

    // Called under the store lock. Written beside the file and moved over it, so a reader never sees half of it.
    private void Save()
    {
        var path = _options.CredentialStore;
        if (path.Length == 0)
            return;
        var file = new CredentialFile([.. _held.Select(p => new PersonCredential(p.Key, p.Value.RefreshToken, p.Value.TakenAt))]);
        var next = path + ".next";
        using (var stream = new FileStream(next, new FileStreamOptions
        {
            Mode = FileMode.Create,
            Access = FileAccess.Write,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        }))
            JsonSerializer.Serialize(stream, file, CredentialJson.Default.CredentialFile);
        File.Move(next, path, overwrite: true);
    }

    private sealed record HeldCredential(string RefreshToken, DateTimeOffset TakenAt, string? Access, DateTimeOffset AccessExpiresAt);
}

internal sealed record CredentialFile(IReadOnlyList<PersonCredential> People);

internal sealed record PersonCredential(string Subject, string RefreshToken, DateTimeOffset TakenAt);

internal sealed record TokenAnswer(
    [property: JsonPropertyName("access_token")] string? AccessToken,
    [property: JsonPropertyName("refresh_token")] string? RefreshToken,
    [property: JsonPropertyName("issued_token_type")] string? IssuedTokenType);

internal sealed record TokenRefusal(
    [property: JsonPropertyName("error")] string? Error,
    [property: JsonPropertyName("error_description")] string? Description);

internal sealed record Discovery([property: JsonPropertyName("token_endpoint")] string? TokenEndpoint);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(CredentialFile))]
[JsonSerializable(typeof(TokenAnswer))]
[JsonSerializable(typeof(TokenRefusal))]
[JsonSerializable(typeof(Discovery))]
internal sealed partial class CredentialJson : JsonSerializerContext;
