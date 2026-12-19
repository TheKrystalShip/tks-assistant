using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

using Microsoft.Extensions.Options;

namespace TheKrystalShip.Assistant.Front.Identity;

/// <summary>Why the identity provider did not give a grant, or a token from one.</summary>
internal enum GrantFailure
{
    /// <summary>The grant is not live: lapsed, ended, replaced, or its person has no access any more. It never comes back by retrying.</summary>
    Ended,

    /// <summary>The person does not hold the product's <c>assistant.use</c> action.</summary>
    NotEntitled,

    /// <summary>The provider refused the front itself, or the request was not one it takes.</summary>
    Refused,

    /// <summary>The provider could not be reached or could not answer.</summary>
    Unavailable,
}

/// <summary>A refusal of a grant's request by the identity provider. Its message never holds a token.</summary>
internal sealed class GrantException(GrantFailure failure, string message) : Exception(message)
{
    public GrantFailure Failure { get; } = failure;
}

/// <summary>What a token endpoint gave: the token and how long it lives.</summary>
internal sealed record IssuedToken(string Token, TimeSpan Lifetime);

/// <summary>
/// The front as the <c>assistant</c> application's confidential client for the standing grants: it starts and renews a
/// person's grant, trades a grant for a product's access token, and takes the assistant's own token for reading an agent's
/// definition. Every request authenticates with HTTP Basic.
/// </summary>
internal sealed class GrantClient(HttpClient http, IOptions<FrontOptions> options)
{
    private const string TokenExchange = "urn:ietf:params:oauth:grant-type:token-exchange";
    private const string AccessTokenType = "urn:ietf:params:oauth:token-type:access_token";
    private const string RefreshTokenType = "urn:ietf:params:oauth:token-type:refresh_token";

    private readonly AuthLinkOptions _auth = options.Value.Auth;

    /// <summary>Trades a person's live <c>assistant</c> access token for the refresh token of their grant. A newer grant ends the old.</summary>
    public async Task<IssuedToken> StartAsync(string accessToken, CancellationToken cancellationToken) =>
        RefreshOf(await TokenAsync(
            [
                ("grant_type", TokenExchange),
                ("subject_token", accessToken),
                ("subject_token_type", AccessTokenType),
                ("requested_token_type", RefreshTokenType),
            ],
            cancellationToken));

    /// <summary>Renews a grant: the answer is its next refresh token, and the one presented is spent.</summary>
    public async Task<IssuedToken> RenewAsync(string refreshToken, CancellationToken cancellationToken) =>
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

    private static IssuedToken RefreshOf(GrantTokenAnswer answer) =>
        answer.RefreshToken is { Length: > 0 } refresh
            ? new IssuedToken(refresh, TimeSpan.FromSeconds(Math.Max(0, answer.ExpiresIn)))
            : answer.AccessToken is { Length: > 0 } token
                ? new IssuedToken(token, TimeSpan.FromSeconds(Math.Max(0, answer.ExpiresIn)))
                : throw new GrantException(GrantFailure.Unavailable, "The identity provider answered no grant.");

    private async Task<GrantTokenAnswer> TokenAsync(IEnumerable<(string, string)> form, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(new Uri(_auth.Address.TrimEnd('/') + "/"), "token"))
        {
            Content = new FormUrlEncodedContent(form.Select(f => new KeyValuePair<string, string>(f.Item1, f.Item2))),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(
            $"{Uri.EscapeDataString(_auth.ClientId)}:{Uri.EscapeDataString(_auth.ClientSecret)}")));

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            throw new GrantException(GrantFailure.Unavailable, $"The identity provider could not be reached: {ex.Message}");
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
                throw await FailureOfAsync(response, cancellationToken);

            try
            {
                return await response.Content.ReadFromJsonAsync(AuthJsonContext.Default.GrantTokenAnswer, cancellationToken)
                    ?? throw new GrantException(GrantFailure.Unavailable, "The identity provider answered no token.");
            }
            catch (JsonException)
            {
                throw new GrantException(GrantFailure.Unavailable, "The identity provider's answer was not readable.");
            }
        }
    }

    private static async Task<GrantException> FailureOfAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        OAuthErrorBody? body = null;
        try
        {
            body = await response.Content.ReadFromJsonAsync(AuthJsonContext.Default.OAuthErrorBody, cancellationToken);
        }
        catch (JsonException)
        {
        }

        var said = body?.Error ?? "";
        return said switch
        {
            "invalid_grant" => new GrantException(GrantFailure.Ended, body?.ErrorDescription ?? "The grant has ended."),
            "access_denied" => new GrantException(GrantFailure.NotEntitled, body?.ErrorDescription ?? "The person does not hold the product's assistant."),
            _ when response.StatusCode >= HttpStatusCode.InternalServerError || said is "temporarily_unavailable"
                => new GrantException(GrantFailure.Unavailable, $"The identity provider could not answer ({(int)response.StatusCode})."),
            _ => new GrantException(GrantFailure.Refused, $"The identity provider refused the request: {(said.Length > 0 ? said : ((int)response.StatusCode).ToString())}."),
        };
    }
}
