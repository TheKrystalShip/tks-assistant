using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Assistant.Front.Identity;

/// <summary>
/// The person a request is from, and the one agent it may reach. Everything here comes from a site's token and the
/// exchange of it, or from the front's configuration when it signs nobody in, never from the request's own words.
/// </summary>
internal sealed class Caller
{
    public required string Subject { get; init; }

    public required string DisplayName { get; init; }

    /// <summary>The agent the request opens: the only agent this caller's requests reach.</summary>
    public required string Agent { get; init; }

    public required FrontAgentOptions AgentOptions { get; init; }

    /// <summary>
    /// The person's <c>assistant</c> access token, which the front starts their grant with. Never logged. Null for the person
    /// of a front that signs nobody in, who has no grant.
    /// </summary>
    public string? AssistantToken { get; init; }

    /// <summary>When the sign-in lapses; null for the person of a front that signs nobody in.</summary>
    public DateTimeOffset? Until { get; init; }

    /// <summary>Whether the person may draw pictures.</summary>
    public required bool MayDraw { get; init; }

    /// <summary>Whether the person may see the models, and mark the knowledge and the tool switches as the operator.</summary>
    public required bool MaySeeModels { get; init; }

    /// <summary>Whether the person may read other people's conversations with the agent.</summary>
    public required bool MayReview { get; init; }

    /// <summary>Whether the person may delete everything the assistant keeps of them, whether or not they may use it.</summary>
    public required bool MayDelete { get; init; }

    public override string ToString() => $"Caller {{ Subject = {Subject}, Agent = {Agent} }}";
}

/// <summary>A sign-in the front refuses: a status, a sentence for the person and the code a client acts on.</summary>
internal sealed class SignInException(int status, string code, string message) : Exception(message)
{
    public int Status { get; } = status;

    public string Code { get; } = code;
}

/// <summary>
/// Signs people in from the token they already hold for a product's site. The front exchanges it at the identity provider
/// for an <c>assistant</c> token, remembers the answer by a hash of the site's token until it expires, and names the agent
/// whose audience the provider says the site's token had.
/// </summary>
internal sealed class SignIns(AuthClient auth, IOptions<FrontOptions> options, TimeProvider clock)
{
    private const int Stripes = 64;

    private readonly FrontOptions _options = options.Value;
    private readonly ConcurrentDictionary<string, Remembered> _remembered = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim[] _gates = [.. Enumerable.Range(0, Stripes).Select(_ => new SemaphoreSlim(1, 1))];

    /// <summary>How many sign-ins are remembered.</summary>
    public int Count => _remembered.Count;

    /// <summary>The caller a bearer token is, or a <see cref="SignInException"/> saying why nobody.</summary>
    public Task<Caller> ResolveAsync(string? siteToken, CancellationToken cancellationToken) => ResolveAsync(siteToken, orDelete: false, cancellationToken);

    /// <summary>The same for a person who may use the assistant or may delete what it keeps of them.</summary>
    public Task<Caller> ResolveForHoldingsAsync(string? siteToken, CancellationToken cancellationToken) => ResolveAsync(siteToken, orDelete: true, cancellationToken);

    private async Task<Caller> ResolveAsync(string? siteToken, bool orDelete, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(siteToken))
            throw new SignInException(401, "unauthorized", "Sign in to use the assistant.");

        var caller = await ResolveTokenAsync(siteToken, cancellationToken);
        if (!caller.MayUse && !(orDelete && caller.Caller.MayDelete))
            throw new SignInException(403, Relay.WireErrors.NotEntitled, "You may not use this assistant.");
        return caller.Caller;
    }

    private async Task<SignedIn> ResolveTokenAsync(string siteToken, CancellationToken cancellationToken)
    {
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(siteToken)));
        if (Recall(key) is { } held)
            return held;

        var gate = _gates[Convert.ToInt32(key[..4], 16) % Stripes];
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (Recall(key) is { } raced)
                return raced;

            var (caller, until) = await ExchangeAsync(siteToken, cancellationToken);
            if (until > clock.GetUtcNow())
            {
                _remembered[key] = new Remembered(caller, until);
                Trim();
            }

            return caller;
        }
        finally
        {
            gate.Release();
        }
    }

    private SignedIn? Recall(string key) =>
        _remembered.TryGetValue(key, out var held) && held.Until > clock.GetUtcNow() ? held.Caller : null;

    private async Task<(SignedIn Caller, DateTimeOffset Until)> ExchangeAsync(string siteToken, CancellationToken cancellationToken)
    {
        var site = Claims(siteToken);
        Exchanged exchanged;
        try
        {
            exchanged = await auth.ExchangeSiteTokenAsync(siteToken, cancellationToken);
        }
        catch (AuthException ex) when (ex.Failure == AuthFailure.TokenRefused)
        {
            throw new SignInException(401, "unauthorized", "Sign in to use the assistant.");
        }
        catch (AuthException ex) when (ex.Failure == AuthFailure.Unavailable)
        {
            throw new SignInException(502, "upstream-unavailable", "Sign-in is unavailable right now. Try again in a moment.");
        }
        catch (AuthException)
        {
            throw new SignInException(503, "assistant-unavailable", "The assistant is unavailable.");
        }

        var agent = _options.Agents.FirstOrDefault(a =>
            exchanged.SubjectAudience is { Length: > 0 } audience && string.Equals(a.Value.Audience, audience, StringComparison.Ordinal));
        if (agent.Value is null)
            throw new SignInException(403, "forbidden", "That sign-in does not open an assistant.");

        var assistant = Claims(exchanged.AssistantToken);
        if (site?.Sub is not { Length: > 0 } subject || assistant?.Sub != subject)
            throw new SignInException(502, "upstream-unavailable", "Sign-in is unavailable right now. Try again in a moment.");

        var now = clock.GetUtcNow();
        var exchangeUntil = now + exchanged.Lifetime - _options.ExchangeSkew;
        var until = site.Exp is { } exp && DateTimeOffset.FromUnixTimeSeconds(exp) < exchangeUntil
            ? DateTimeOffset.FromUnixTimeSeconds(exp)
            : exchangeUntil;

        var siteActions = new HashSet<string>(site.Actions ?? [], StringComparer.Ordinal);
        var assistantActions = new HashSet<string>(assistant.Actions ?? [], StringComparer.Ordinal);
        return (new SignedIn(
            new Caller
            {
                Subject = subject,
                DisplayName = site.Name is { Length: > 0 } name ? name : site.PreferredUsername is { Length: > 0 } user ? user : subject,
                Agent = agent.Key,
                AgentOptions = agent.Value,
                AssistantToken = exchanged.AssistantToken,
                Until = until,
                MayDraw = assistantActions.Contains(AssistantApplication.Draw),
                MaySeeModels = assistantActions.Contains(AssistantApplication.Models),
                MayReview = siteActions.Contains(agent.Value.ReviewAction),
                MayDelete = siteActions.Contains(agent.Value.DeleteAction),
            },
            siteActions.Contains(agent.Value.UseAction)), until);
    }

    // The claims of a compact JWT's payload; null when it is not one.
    internal static TokenClaims? Claims(string token)
    {
        var parts = token.Split('.');
        if (parts.Length != 3)
            return null;

        try
        {
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            return JsonSerializer.Deserialize(Convert.FromBase64String(payload), AuthJsonContext.Default.TokenClaims);
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return null;
        }
    }

    // Forgets what has expired, then the oldest, so the table holds at most what the options allow.
    private void Trim()
    {
        if (_remembered.Count <= _options.MaxRememberedSignIns)
            return;

        var now = clock.GetUtcNow();
        foreach (var expired in _remembered.Where(r => r.Value.Until <= now).Select(r => r.Key).ToList())
            _remembered.TryRemove(expired, out _);

        foreach (var oldest in _remembered.OrderBy(r => r.Value.Until).Take(Math.Max(0, _remembered.Count - _options.MaxRememberedSignIns)).Select(r => r.Key).ToList())
            _remembered.TryRemove(oldest, out _);
    }

    private sealed record Remembered(SignedIn Caller, DateTimeOffset Until);

    // The caller a token is, and whether its site's token opens the agent to them at all.
    private sealed record SignedIn(Caller Caller, bool MayUse);
}
