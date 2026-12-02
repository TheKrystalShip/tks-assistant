using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using TheKrystalShip.Assistant.Suite.World;

namespace TheKrystalShip.Assistant.Suite.Hosting;

/// <summary>
/// The identity provider the in-process harness meets, on a loopback port of its own: it starts and renews grants, trades
/// them for the world server's person tokens, gives the assistant's own token from the world server, and answers that the
/// case's person holds the agent's application. Its product tokens expire as they are issued, so every call carries a token
/// the world server minted for the case that runs now.
/// </summary>
public sealed class FakeIdentity : IAsyncDisposable
{
    private const string TokenExchange = "urn:ietf:params:oauth:grant-type:token-exchange";
    private const string RefreshTokenType = "urn:ietf:params:oauth:token-type:refresh_token";

    private readonly WebApplication _app;
    private readonly WorldClient _world;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, string> _live = new(StringComparer.Ordinal);
    private int _issued;

    private FakeIdentity(WebApplication app, WorldClient world)
    {
        _app = app;
        _world = world;
    }

    /// <summary>The provider's address.</summary>
    public string Address { get; private set; } = "";

    /// <summary>The application the case's person holds, as the world server named it.</summary>
    public string Application { get; set; } = "";

    /// <summary>The audience of the application's tokens.</summary>
    public string Audience { get; set; } = "";

    public static async Task<FakeIdentity> StartAsync(WorldClient world, CancellationToken cancellationToken)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        var identity = new FakeIdentity(app, world);
        app.MapPost("/token", (RequestDelegate)identity.TokenAsync);
        app.MapPost("/assistant/entitlements", (RequestDelegate)identity.EntitlementsAsync);
        await app.StartAsync(cancellationToken);
        identity.Address = app.Services.GetRequiredService<IServer>().Features.GetRequiredFeature<IServerAddressesFeature>().Addresses.First();
        return identity;
    }

    private async Task TokenAsync(HttpContext http)
    {
        var form = await http.Request.ReadFormAsync(http.RequestAborted);
        var grant = form["grant_type"].ToString();
        if (grant == "client_credentials")
        {
            await Answer(http, new IssuedAnswer(await _world.AssistantTokenAsync(http.RequestAborted), "Bearer", 0));
            return;
        }

        if (grant == "refresh_token")
        {
            string next;
            lock (_gate)
            {
                if (!_live.Remove(form["refresh_token"].ToString(), out var who))
                {
                    next = "";
                }
                else
                {
                    next = "refresh-" + ++_issued;
                    _live[next] = who;
                }
            }

            await (next.Length == 0
                ? Refuse(http, "invalid_grant")
                : Answer(http, new IssuedAnswer("unused", "Bearer", 300, RefreshToken: next)));
            return;
        }

        if (grant != TokenExchange)
        {
            await Refuse(http, "unsupported_grant_type");
            return;
        }

        var subjectToken = form["subject_token"].ToString();
        if (form["subject_token_type"].ToString() == RefreshTokenType)
        {
            string? subject;
            lock (_gate)
                _live.TryGetValue(subjectToken, out subject);
            await (subject is null
                ? Refuse(http, "invalid_grant")
                : Answer(http, new IssuedAnswer(await _world.PersonTokenAsync(subject, http.RequestAborted), "Bearer", 0)));
            return;
        }

        // A person's live access token starts their grant; a newer grant ends the older.
        if (SubjectOf(subjectToken) is not { } started)
        {
            await Refuse(http, "invalid_grant");
            return;
        }

        string refresh;
        lock (_gate)
        {
            foreach (var older in _live.Where(l => l.Value == started).Select(l => l.Key).ToList())
                _live.Remove(older);
            refresh = "refresh-" + ++_issued;
            _live[refresh] = started;
        }

        await Answer(http, new IssuedAnswer(refresh, "N_A", 2_592_000, IssuedTokenType: RefreshTokenType));
    }

    private async Task EntitlementsAsync(HttpContext http)
    {
        var asked = await JsonSerializer.DeserializeAsync(http.Request.Body, IdentityJsonContext.Default.EntitlementsQuestion, http.RequestAborted);
        var held = Application.Length == 0
            ? []
            : new[] { new HeldApplication(Application, Application, Audience, Application + ":assistant.use") };
        await http.Response.WriteAsJsonAsync(new EntitlementsReply(asked?.Subject ?? "", held), IdentityJsonContext.Default.EntitlementsReply, cancellationToken: http.RequestAborted);
    }

    private static Task Answer(HttpContext http, IssuedAnswer answer) =>
        http.Response.WriteAsJsonAsync(answer, IdentityJsonContext.Default.IssuedAnswer, cancellationToken: http.RequestAborted);

    private static Task Refuse(HttpContext http, string error)
    {
        http.Response.StatusCode = StatusCodes.Status400BadRequest;
        return http.Response.WriteAsJsonAsync(new OAuthRefusal(error), IdentityJsonContext.Default.OAuthRefusal, cancellationToken: http.RequestAborted);
    }

    /// <summary>The <c>sub</c> of a JWT, read without verifying it: the world server minted it.</summary>
    public static string? SubjectOf(string jwt)
    {
        var parts = jwt.Split('.');
        if (parts.Length != 3)
            return null;
        try
        {
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            return JsonSerializer.Deserialize(Encoding.UTF8.GetString(Convert.FromBase64String(payload)), IdentityJsonContext.Default.JwtClaims)?.Sub;
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}

public sealed record IssuedAnswer(
    [property: JsonPropertyName("access_token")] string AccessToken,
    [property: JsonPropertyName("token_type")] string TokenType,
    [property: JsonPropertyName("expires_in")] long ExpiresIn,
    [property: JsonPropertyName("refresh_token")] string? RefreshToken = null,
    [property: JsonPropertyName("issued_token_type")] string? IssuedTokenType = null);

public sealed record OAuthRefusal([property: JsonPropertyName("error")] string Error);

public sealed record EntitlementsQuestion([property: JsonPropertyName("subject")] string Subject);

public sealed record HeldApplication(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("audience")] string Audience,
    [property: JsonPropertyName("action")] string Action);

public sealed record EntitlementsReply(
    [property: JsonPropertyName("subject")] string Subject,
    [property: JsonPropertyName("applications")] IReadOnlyList<HeldApplication> Applications);

public sealed record JwtClaims([property: JsonPropertyName("sub")] string? Sub);

/// <summary>The identity provider's wire, in its own (OAuth) spelling.</summary>
[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(IssuedAnswer))]
[JsonSerializable(typeof(OAuthRefusal))]
[JsonSerializable(typeof(EntitlementsQuestion))]
[JsonSerializable(typeof(EntitlementsReply))]
[JsonSerializable(typeof(JwtClaims))]
internal sealed partial class IdentityJsonContext : JsonSerializerContext;
