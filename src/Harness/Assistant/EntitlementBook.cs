using System.Collections.Concurrent;

using Microsoft.Extensions.Options;

namespace TheKrystalShip.Harness.Assistant;

/// <summary>
/// Which agents a person holds, from the identity provider's entitlement lookup, trusted for a short while: the person's
/// application must stand among those they hold. A person who lost the product's <c>assistant.use</c> action reaches
/// its agent no more once the cached answer lapses, which is at most a minute.
/// </summary>
internal sealed class EntitlementBook(AuthClient auth, IOptions<AssistantOptions> options, TimeProvider clock)
{
    private static readonly TimeSpan Longest = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<string, (IReadOnlySet<string> Held, DateTimeOffset Until)> _held = new(StringComparer.Ordinal);

    /// <summary>The ids of the applications whose agents the person holds.</summary>
    /// <exception cref="AuthException">The provider could not answer.</exception>
    public async Task<IReadOnlySet<string>> HeldAsync(string subject, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        if (_held.TryGetValue(subject, out var known) && known.Until > now)
            return known.Held;

        var held = await auth.EntitlementsAsync(subject, cancellationToken);
        var ttl = options.Value.EntitlementTtl;
        _held[subject] = (held, clock.GetUtcNow() + (ttl > Longest ? Longest : ttl));
        return held;
    }

    /// <summary>Whether the person holds the application's <c>assistant.use</c> action.</summary>
    public async Task<bool> HoldsAsync(string subject, string application, CancellationToken cancellationToken) =>
        (await HeldAsync(subject, cancellationToken)).Contains(application);

    /// <summary>Forgets what is known of the person, so the next question goes to the provider.</summary>
    public void Forget(string subject) => _held.TryRemove(subject, out _);
}
