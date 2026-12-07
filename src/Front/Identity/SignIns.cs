using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Assistant.Front.Identity;

/// <summary>
/// The person a request is from, and the one agent it may reach. Everything here comes from a site's token and the
/// exchange of it, never from the request's own words.
/// </summary>
internal sealed class Caller
{
    public required string Subject { get; init; }

    public required string DisplayName { get; init; }

    /// <summary>The agent the site's token opens: the only agent this caller's requests reach.</summary>
    public required string Agent { get; init; }

    public required FrontAgentOptions AgentOptions { get; init; }

    /// <summary>The person's <c>assistant</c> access token, handed to the harness to start their grant. Never logged.</summary>
    public required string AssistantToken { get; init; }

    public required IReadOnlySet<string> SiteActions { get; init; }

    public required IReadOnlySet<string> AssistantActions { get; init; }

    /// <summary>Whether the <c>assistant</c> token lists the drawing action.</summary>
    public bool MayDraw => AssistantActions.Contains(AssistantApplication.Draw);

    /// <summary>Whether the <c>assistant</c> token lists the action of seeing the models.</summary>
    public bool MaySeeModels => AssistantActions.Contains(AssistantApplication.Models);

    /// <summary>Whether the site's token lists the agent's application's review action.</summary>
    public bool MayReview => SiteActions.Contains(AgentOptions.ReviewAction);

    /// <summary>Whether the site's token lists the agent's application's knowledge action.</summary>
    public bool MayKeepKnowledge => SiteActions.Contains(AgentOptions.KnowledgeAction);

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
    public async Task<Caller> ResolveAsync(string? siteToken, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(siteToken))
            throw new SignInException(401, "unauthorized", "Sign in to use the assistant.");

        var caller = await ResolveTokenAsync(siteToken, cancellationToken);
        if (!caller.SiteActions.Contains(caller.AgentOptions.UseAction))
            throw new SignInException(403, HarnessErrors.NotEntitled, "You may not use this assistant.");
        return caller;
    }

    private async Task<Caller> ResolveTokenAsync(string siteToken, CancellationToken cancellationToken)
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

    private Caller? Recall(string key) =>
        _remembered.TryGetValue(key, out var held) && held.Until > clock.GetUtcNow() ? held.Caller : null;

    private async Task<(Caller Caller, DateTimeOffset Until)> ExchangeAsync(string siteToken, CancellationToken cancellationToken)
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

        return (new Caller
        {
            Subject = subject,
            DisplayName = site.Name is { Length: > 0 } name ? name : site.PreferredUsername is { Length: > 0 } user ? user : subject,
            Agent = agent.Key,
            AgentOptions = agent.Value,
            AssistantToken = exchanged.AssistantToken,
            SiteActions = new HashSet<string>(site.Actions ?? [], StringComparer.Ordinal),
            AssistantActions = new HashSet<string>(assistant.Actions ?? [], StringComparer.Ordinal),
        }, until);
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

    private sealed record Remembered(Caller Caller, DateTimeOffset Until);
}
