using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Harness.Tools;

namespace TheKrystalShip.Harness.Assistant;

/// <summary>
/// The harness's standing grant for each person, and the product tokens made from it. A grant is what lets the harness act
/// as a person at a product without them present: it is started with the person's live <c>assistant</c> token, kept
/// durably, and traded for a product's access token whenever a call needs one.
/// </summary>
/// <remarks>
/// <para>
/// <b>Everything for one person runs one at a time.</b> Starting a grant, renewing it and trading it share a lock per
/// person: a refresh token used twice ends the grant, and one person's turns on two agents would otherwise race.
/// </para>
/// <para>
/// <b>A product token is cached</b> until shortly before it expires, per person and audience. A grant that ends takes its
/// cached tokens with it; a token already out lives out its own short lifetime at the product.
/// </para>
/// <para>
/// <b>A token is never logged</b>, and no message of this class carries one.
/// </para>
/// </remarks>
internal sealed class GrantBook
{
    private const int StoreAttempts = 3;

    private readonly AuthClient _auth;
    private readonly GrantStore _store;
    private readonly AssistantOptions _options;
    private readonly TimeProvider _clock;
    private readonly ILogger<GrantBook> _logger;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _waiting = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, GrantRecord> _grants = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _unsaved = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string Subject, string Audience), (string Token, DateTimeOffset Until)> _tokens = new();

    public GrantBook(
        AuthClient auth, GrantStore store, IOptions<AssistantOptions> options, TimeProvider clock, ILogger<GrantBook> logger)
    {
        _auth = auth;
        _store = store;
        _options = options.Value;
        _clock = clock;
        _logger = logger;
        foreach (var grant in store.All())
            _grants[grant.Subject] = grant;
    }

    /// <summary>Raised, with the person's subject, when a grant is started: what waited on the person can go on.</summary>
    public event Action<string>? Started;

    /// <summary>Whether the person's grant is held and has not ended.</summary>
    public bool Holds(string subject) => _grants.TryGetValue(subject, out var grant) && grant.EndedAt is null;

    /// <summary>Where the person's grant stands, which never carries the grant itself.</summary>
    public Agent.Contracts.GrantState StateOf(string subject) =>
        _grants.TryGetValue(subject, out var grant)
            ? new Agent.Contracts.GrantState
            {
                Active = grant.EndedAt is null,
                StartedAt = grant.StartedAt,
                UsedAt = grant.UsedAt,
                EndedAt = grant.EndedAt,
                EndedBecause = grant.EndedBecause,
            }
            : new Agent.Contracts.GrantState();

    /// <summary>
    /// Starts the person's grant from a live <c>assistant</c> access token of theirs, which also renews a grant they hold:
    /// a newer grant ends the older at the provider. The token must be the named person's.
    /// </summary>
    /// <exception cref="AuthException">The provider refused the token, or could not be reached.</exception>
    /// <exception cref="ArgumentException">The token is not a token of <paramref name="subject"/>.</exception>
    public async Task StartAsync(string subject, string accessToken, CancellationToken cancellationToken)
    {
        if (SubjectOf(accessToken) != subject)
            throw new ArgumentException("The token is not the person's.", nameof(accessToken));

        using var _ = await LockAsync(subject, cancellationToken);
        var issued = await _auth.StartGrantAsync(accessToken, cancellationToken);
        var now = _clock.GetUtcNow();
        Keep(new GrantRecord { Subject = subject, RefreshToken = issued.Token, StartedAt = now, UsedAt = now });
        ForgetTokens(subject);
        _logger.LogInformation("Started the assistant grant of {Subject}", subject);
        Started?.Invoke(subject);
    }

    /// <summary>
    /// The access token of the product whose audience is <paramref name="audience"/>, as the person. A grant not renewed
    /// for a while is renewed first.
    /// </summary>
    /// <exception cref="AuthException">
    /// <see cref="AuthFailure.GrantEnded"/> when the person has no live grant, <see cref="AuthFailure.NotEntitled"/> when
    /// they no longer hold the product's assistant, and <see cref="AuthFailure.Unavailable"/> when the provider cannot answer.
    /// </exception>
    public async Task<string> ProductTokenAsync(string subject, string audience, CancellationToken cancellationToken)
    {
        using var _ = await LockAsync(subject, cancellationToken);
        var now = _clock.GetUtcNow();
        if (_tokens.TryGetValue((subject, audience), out var cached) && cached.Until > now)
            return cached.Token;

        if (!_grants.TryGetValue(subject, out var grant) || grant.EndedAt is not null)
            throw new AuthException(AuthFailure.GrantEnded, "The person has no assistant grant.");

        try
        {
            if (now - grant.UsedAt >= _options.GrantRenewAfter)
                grant = await RenewAsync(grant, cancellationToken);

            var issued = await _auth.ProductTokenAsync(grant.RefreshToken, audience, cancellationToken);
            var until = _clock.GetUtcNow() + issued.Lifetime - _options.TokenSkew;
            _tokens[(subject, audience)] = (issued.Token, until);
            Keep(grant with { UsedAt = _clock.GetUtcNow() });
            return issued.Token;
        }
        catch (AuthException ex) when (ex.Failure == AuthFailure.GrantEnded)
        {
            End(grant, ex.Message);
            throw;
        }
    }

    /// <summary>Ends the person's grant as the harness learned it had ended elsewhere.</summary>
    public void Ended(string subject, string because)
    {
        if (_grants.TryGetValue(subject, out var grant) && grant.EndedAt is null)
            End(grant, because);
    }

    // The provider spends the refresh token it is given and answers the next one, so the answer is held and persisted before
    // anything else is done: the spent token is never presented again, whatever the store does. A renewal the provider
    // refuses as an ended grant ends it here, and the person is asked to sign in.
    private async Task<GrantRecord> RenewAsync(GrantRecord grant, CancellationToken cancellationToken)
    {
        var issued = await _auth.RenewGrantAsync(grant.RefreshToken, cancellationToken);
        var renewed = grant with { RefreshToken = issued.Token, UsedAt = _clock.GetUtcNow() };
        _grants[grant.Subject] = renewed;
        Keep(renewed);
        return renewed;
    }

    private void End(GrantRecord grant, string because)
    {
        Keep(grant with { EndedAt = _clock.GetUtcNow(), EndedBecause = because });
        ForgetTokens(grant.Subject);
        _logger.LogInformation("The assistant grant of {Subject} has ended: {Because}", grant.Subject, because);
    }

    // The grant held in memory is the one the provider last answered. The store is written to match, and a write that fails is
    // tried again by the next change, so a grant is lost only when the process ends before any write succeeds.
    private void Keep(GrantRecord grant)
    {
        _grants[grant.Subject] = grant;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                _store.Write(grant);
                _unsaved.TryRemove(grant.Subject, out _);
                return;
            }
            catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException)
            {
                _unsaved[grant.Subject] = 0;
                if (attempt == StoreAttempts)
                {
                    _logger.LogError(ex, "The assistant grant of {Subject} could not be written; it is held in memory", grant.Subject);
                    return;
                }
            }
        }
    }

    /// <summary>The subjects whose latest grant is held in memory and is not yet in the store.</summary>
    internal IReadOnlyCollection<string> Unsaved => [.. _unsaved.Keys];

    private void ForgetTokens(string subject)
    {
        foreach (var key in _tokens.Keys.Where(k => k.Subject == subject).ToList())
            _tokens.TryRemove(key, out _);
    }

    /// <summary>How many operations of the person's wait for the one that runs. A caller that wants to see them queue reads this.</summary>
    internal int Waiting(string subject) => _waiting.GetValueOrDefault(subject);

    private async Task<Releaser> LockAsync(string subject, CancellationToken cancellationToken)
    {
        var gate = _locks.GetOrAdd(subject, _ => new SemaphoreSlim(1, 1));
        _waiting.AddOrUpdate(subject, 1, (_, n) => n + 1);
        try
        {
            await gate.WaitAsync(cancellationToken);
        }
        finally
        {
            _waiting.AddOrUpdate(subject, 0, (_, n) => n - 1);
        }

        return new Releaser(gate);
    }

    private sealed class Releaser(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }

    // The provider accepts the token as the subject of an exchange only when it is live and its own, so what it says of the
    // person is read here, not trusted from the caller.
    private static string? SubjectOf(string accessToken)
    {
        var parts = accessToken.Split('.');
        if (parts.Length != 3)
            return null;
        try
        {
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            return JsonSerializer.Deserialize(Convert.FromBase64String(payload), AssistantJsonContext.Default.TokenClaims)?.Subject;
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return null;
        }
    }
}
