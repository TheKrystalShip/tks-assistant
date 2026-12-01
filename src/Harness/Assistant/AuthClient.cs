using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

using Microsoft.Extensions.Options;

namespace TheKrystalShip.Harness.Assistant;

/// <summary>Why a call to the identity provider did not give what it was asked for.</summary>
internal enum AuthFailure
{
    /// <summary>The grant is not live: lapsed, ended, replaced, or its person has no access any more. It never comes back by retrying.</summary>
    GrantEnded,

    /// <summary>The person does not hold the product's <c>assistant.use</c> action.</summary>
    NotEntitled,

    /// <summary>The provider refused the harness itself, or the request was not one it takes.</summary>
    Refused,

    /// <summary>The provider could not be reached or could not answer.</summary>
    Unavailable,
}

/// <summary>A refusal by the identity provider. Its message never holds a token.</summary>
internal sealed class AuthException(AuthFailure failure, string message) : Exception(message)
{
    public AuthFailure Failure { get; } = failure;
}

/// <summary>What a token endpoint gave: the token and how long it lives.</summary>
internal sealed record IssuedToken(string Token, TimeSpan Lifetime);

/// <summary>
/// The harness as the <c>assistant</c> application's confidential client at the identity provider: it starts and renews a
/// person's grant, trades a grant for a product's access token, reads definitions with its own credentials and asks
/// which agents a person holds. Every request authenticates with HTTP Basic.
/// </summary>
internal sealed class AuthClient(HttpClient http, IOptions<AssistantOptions> options)
{
    private const string TokenExchange = "urn:ietf:params:oauth:grant-type:token-exchange";
    private const string AccessTokenType = "urn:ietf:params:oauth:token-type:access_token";
    private const string RefreshTokenType = "urn:ietf:params:oauth:token-type:refresh_token";

    private readonly AuthOptions _auth = options.Value.Auth;

    /// <summary>Trades a person's live <c>assistant</c> access token for the refresh token of their grant. A newer grant ends the old.</summary>
    public async Task<IssuedToken> StartGrantAsync(string accessToken, CancellationToken cancellationToken) =>
        RefreshOf(await TokenAsync(
            [
                ("grant_type", TokenExchange),
                ("subject_token", accessToken),
                ("subject_token_type", AccessTokenType),
                ("requested_token_type", RefreshTokenType),
            ],
            cancellationToken));

    /// <summary>Renews a grant: the answer is its next refresh token, and the one presented is spent.</summary>
    public async Task<IssuedToken> RenewGrantAsync(string refreshToken, CancellationToken cancellationToken) =>
        RefreshOf(await TokenAsync([("grant_type", "refresh_token"), ("refresh_token", refreshToken)], cancellationToken));

    /// <summary>Trades a grant for the access token of the product whose audience is <paramref name="audience"/>. Rotates nothing.</summary>
    public async Task<IssuedToken> ProductTokenAsync(string refreshToken, string audience, CancellationToken cancellationToken)
    {
        var answer = await TokenAsync(
            [
                ("grant_type", TokenExchange),
                ("subject_token", refreshToken),
                ("subject_token_type", RefreshTokenType),
                ("audience", audience),
            ],
            cancellationToken);
        return new IssuedToken(answer.AccessToken, TimeSpan.FromSeconds(Math.Max(0, answer.ExpiresIn)));
    }

    /// <summary>The assistant's own token for a product's audience, which names no person and opens only its definition.</summary>
    public async Task<IssuedToken> ClientTokenAsync(string audience, CancellationToken cancellationToken)
    {
        var answer = await TokenAsync([("grant_type", "client_credentials"), ("audience", audience)], cancellationToken);
        return new IssuedToken(answer.AccessToken, TimeSpan.FromSeconds(Math.Max(0, answer.ExpiresIn)));
    }

    /// <summary>The ids of the applications whose agents the person holds the <c>assistant.use</c> action of.</summary>
    public async Task<IReadOnlySet<string>> EntitlementsAsync(string subject, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Url("/assistant/entitlements"))
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new EntitlementsRequest { Subject = subject }, AssistantJsonContext.Default.EntitlementsRequest),
                Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = Basic();

        using var response = await SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw await FailureOfAsync(response, cancellationToken);

        try
        {
            var answer = await response.Content.ReadFromJsonAsync(AssistantJsonContext.Default.EntitlementsAnswer, cancellationToken);
            return answer is null
                ? throw new AuthException(AuthFailure.Unavailable, "The identity provider answered no entitlements.")
                : answer.Applications.Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            throw new AuthException(AuthFailure.Unavailable, "The identity provider's entitlements were not readable.");
        }
    }

    private static IssuedToken RefreshOf(TokenAnswer answer) =>
        answer.RefreshToken is { Length: > 0 } refresh
            ? new IssuedToken(refresh, TimeSpan.FromSeconds(Math.Max(0, answer.ExpiresIn)))
            : answer.AccessToken is { Length: > 0 } token
                ? new IssuedToken(token, TimeSpan.FromSeconds(Math.Max(0, answer.ExpiresIn)))
                : throw new AuthException(AuthFailure.Unavailable, "The identity provider answered no grant.");

    private async Task<TokenAnswer> TokenAsync(IEnumerable<(string, string)> form, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Url("/token"))
        {
            Content = new FormUrlEncodedContent(form.Select(f => new KeyValuePair<string, string>(f.Item1, f.Item2))),
        };
        request.Headers.Authorization = Basic();

        using var response = await SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw await FailureOfAsync(response, cancellationToken);

        try
        {
            return await response.Content.ReadFromJsonAsync(AssistantJsonContext.Default.TokenAnswer, cancellationToken)
                ?? throw new AuthException(AuthFailure.Unavailable, "The identity provider answered no token.");
        }
        catch (JsonException)
        {
            throw new AuthException(AuthFailure.Unavailable, "The identity provider's answer was not readable.");
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            return await http.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            throw new AuthException(AuthFailure.Unavailable, $"The identity provider could not be reached: {ex.Message}");
        }
    }

    private static async Task<AuthException> FailureOfAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        OAuthErrorBody? body = null;
        try
        {
            body = await response.Content.ReadFromJsonAsync(AssistantJsonContext.Default.OAuthErrorBody, cancellationToken);
        }
        catch (JsonException)
        {
        }

        var said = body?.Error ?? "";
        return said switch
        {
            "invalid_grant" => new AuthException(AuthFailure.GrantEnded, body?.ErrorDescription ?? "The grant has ended."),
            "access_denied" => new AuthException(AuthFailure.NotEntitled, body?.ErrorDescription ?? "The person does not hold the product's assistant."),
            _ when response.StatusCode >= HttpStatusCode.InternalServerError || said is "temporarily_unavailable"
                => new AuthException(AuthFailure.Unavailable, $"The identity provider could not answer ({(int)response.StatusCode})."),
            _ => new AuthException(AuthFailure.Refused, $"The identity provider refused the request: {(said.Length > 0 ? said : ((int)response.StatusCode).ToString())}."),
        };
    }

    private Uri Url(string path) => new(new Uri(_auth.Address.TrimEnd('/') + "/"), path.TrimStart('/'));

    private AuthenticationHeaderValue Basic() =>
        new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(
            $"{Uri.EscapeDataString(_auth.ClientId)}:{Uri.EscapeDataString(_auth.ClientSecret)}")));
}
