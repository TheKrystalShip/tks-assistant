using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

using Microsoft.Extensions.Options;

namespace TheKrystalShip.Assistant.Front.Identity;

/// <summary>Why the identity provider did not give what it was asked for.</summary>
internal enum AuthFailure
{
    /// <summary>The token is not a live access token of a person for a product: expired, revoked, or not one at all.</summary>
    TokenRefused,

    /// <summary>The provider refused the front itself, or the request is not one it takes. An operator acts on it.</summary>
    Misconfigured,

    /// <summary>The provider could not be reached or could not answer.</summary>
    Unavailable,
}

/// <summary>The identity provider refused, or could not answer. Its message never holds a token.</summary>
internal sealed class AuthException(AuthFailure failure, string message) : Exception(message)
{
    public AuthFailure Failure { get; } = failure;
}

/// <summary>What a site's token was exchanged for.</summary>
internal sealed record Exchanged(string AssistantToken, TimeSpan Lifetime, string? SubjectAudience);

/// <summary>
/// The front as the <c>assistant</c> application's confidential client at the identity provider. It makes one request:
/// a person's token for a product's site, traded (RFC 8693) for an <c>assistant</c> token of the same person.
/// </summary>
internal sealed class AuthClient(HttpClient http, IOptions<FrontOptions> options)
{
    private const string TokenExchange = "urn:ietf:params:oauth:grant-type:token-exchange";
    private const string AccessTokenType = "urn:ietf:params:oauth:token-type:access_token";

    private readonly AuthLinkOptions _auth = options.Value.Auth;

    public async Task<Exchanged> ExchangeSiteTokenAsync(string siteToken, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(new Uri(_auth.Address.TrimEnd('/') + "/"), "token"))
        {
            Content = new FormUrlEncodedContent(
            [
                new("grant_type", TokenExchange),
                new("subject_token", siteToken),
                new("subject_token_type", AccessTokenType),
                new("audience", _auth.Audience),
            ]),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(
            $"{Uri.EscapeDataString(_auth.ClientId)}:{Uri.EscapeDataString(_auth.ClientSecret)}")));

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException)
        {
            throw new AuthException(AuthFailure.Unavailable, "The identity provider could not be reached.");
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
                throw await FailureOfAsync(response, cancellationToken);

            try
            {
                var answer = await response.Content.ReadFromJsonAsync(AuthJsonContext.Default.ExchangeAnswer, cancellationToken);
                if (answer is null || answer.AccessToken.Length == 0)
                    throw new AuthException(AuthFailure.Unavailable, "The identity provider answered no token.");
                return new Exchanged(answer.AccessToken, TimeSpan.FromSeconds(Math.Max(0, answer.ExpiresIn)), answer.SubjectAudience);
            }
            catch (JsonException)
            {
                throw new AuthException(AuthFailure.Unavailable, "The identity provider's answer was not readable.");
            }
        }
    }

    private static async Task<AuthException> FailureOfAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        OAuthErrorBody? body = null;
        try
        {
            body = await response.Content.ReadFromJsonAsync(AuthJsonContext.Default.OAuthErrorBody, cancellationToken);
        }
        catch (JsonException)
        {
        }

        if (response.StatusCode >= HttpStatusCode.InternalServerError || body?.Error is "temporarily_unavailable")
            return new AuthException(AuthFailure.Unavailable, $"The identity provider could not answer ({(int)response.StatusCode}).");

        return body?.Error is "invalid_grant" or "invalid_token"
            ? new AuthException(AuthFailure.TokenRefused, "The identity provider does not take that token.")
            : new AuthException(AuthFailure.Misconfigured, $"The identity provider refused the front: {body?.Error ?? ((int)response.StatusCode).ToString()}.");
    }
}
