using System.Collections.Concurrent;

namespace TheKrystalShip.Agent.Confirmations;

/// <summary>
/// Actions waiting on a person, held in memory and redeemed once by their handle.
/// </summary>
/// <remarks>
/// <para>
/// <b>Redemption is single-use.</b> An action approved twice — a double-pressed button, a button and a
/// spoken yes arriving together — is a second execution of something asked for once, so whichever
/// arrives first takes it and the other finds nothing.
/// </para>
/// <para>
/// <b>An owner, when one is given, is the only one who can redeem it,</b> and a handle presented by
/// anybody else is left standing: consuming it would let a wrong guess destroy an action somebody is
/// about to approve. An action held with no owner is redeemable by whoever holds the handle.
/// </para>
/// <para>
/// <b>Held in memory.</b> Right for a proposal minutes old, where one that outlived a restart would be a
/// button carrying out a decision nobody remembers. A host whose proposals must survive a restart keeps
/// them durably and mints the same <see cref="ConfirmationHandle"/>.
/// </para>
/// </remarks>
public sealed class HeldActions<T>(TimeProvider clock)
{
    private readonly ConcurrentDictionary<string, Held> _held = new(StringComparer.Ordinal);

    /// <summary>
    /// Holds <paramref name="action"/> until <paramref name="until"/>, returning its handle.
    /// <paramref name="owner"/> is who alone may redeem it, or null for whoever holds the handle.
    /// </summary>
    public string Hold(T action, DateTimeOffset until, string? owner = null)
    {
        var handle = ConfirmationHandle.New();
        Hold(handle, action, until, owner);
        return handle;
    }

    /// <summary>
    /// Holds <paramref name="action"/> under a handle minted beforehand, for an action that carries its
    /// own handle and so has to exist before it is held.
    /// </summary>
    public void Hold(string handle, T action, DateTimeOffset until, string? owner = null)
    {
        Sweep();
        if (!_held.TryAdd(handle, new Held(action, until, owner)))
            throw new InvalidOperationException("That handle is already holding an action.");
    }

    /// <summary>
    /// Redeems <paramref name="handle"/> on behalf of <paramref name="redeemer"/>, removing it so nothing
    /// can redeem it again, and hands back the <paramref name="action"/> it held.
    /// </summary>
    /// <returns>
    /// False alike for an unknown handle, one already redeemed, one past its expiry, and one belonging to
    /// somebody else — none of them is an action to run.
    /// </returns>
    public bool TryTake(string? handle, string? redeemer, out T action)
    {
        action = default!;
        if (handle is null || !_held.TryGetValue(handle, out var held))
            return false;

        if (held.Owner is not null && !string.Equals(held.Owner, redeemer, StringComparison.Ordinal))
            return false;

        if (!_held.TryRemove(new KeyValuePair<string, Held>(handle, held)))
            return false;

        if (held.Until <= clock.GetUtcNow())
            return false;

        action = held.Action;
        return true;
    }

    /// <summary>An action still waiting, left waiting.</summary>
    public bool TryPeek(string? handle, out T action)
    {
        action = default!;
        if (handle is null || !_held.TryGetValue(handle, out var held) || held.Until <= clock.GetUtcNow())
            return false;

        action = held.Action;
        return true;
    }

    private void Sweep()
    {
        var now = clock.GetUtcNow();
        foreach (var (handle, held) in _held)
        {
            if (held.Until <= now)
                _held.TryRemove(new KeyValuePair<string, Held>(handle, held));
        }
    }

    private sealed record Held(T Action, DateTimeOffset Until, string? Owner);
}
