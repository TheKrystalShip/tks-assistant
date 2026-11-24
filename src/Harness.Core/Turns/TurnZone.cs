using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Llm.Interfaces;

namespace TheKrystalShip.Harness.Turns;

/// <summary>
/// The time zone a turn states and converts local time in, resolved once per turn: the zone the turn names, else
/// the person's <c>time-zone</c> profile field when it holds an IANA id this host knows, else the host's.
/// </summary>
public sealed class TurnZone(IPersonStore store, TimeProvider clock)
{
    /// <summary>The longest zone id a turn may name.</summary>
    public const int MaxIdLength = 64;

    /// <summary>The key of the person's own zone among the base fields.</summary>
    private const string ProfileKey = "time-zone";

    /// <summary>Whether <paramref name="id"/> names a zone this host knows.</summary>
    public static bool IsKnown(string? id) => Find(id) is not null;

    /// <summary>The zone of <paramref name="turn"/>.</summary>
    public async Task<TimeZoneInfo> ResolveAsync(TurnRequest turn, CancellationToken cancellationToken)
    {
        if (Find(turn.TimeZone) is { } named)
            return named;

        var facts = await store.ListFactsAsync(turn.Person.Subject, cancellationToken);
        var stored = facts.FirstOrDefault(f => string.Equals(f.Key, ProfileKey, StringComparison.Ordinal));
        return Find(stored?.Value) ?? clock.LocalTimeZone;
    }

    private static TimeZoneInfo? Find(string? id) =>
        id?.Trim() is { Length: > 0 and <= MaxIdLength } trimmed && TimeZoneInfo.TryFindSystemTimeZoneById(trimmed, out var zone)
            ? zone
            : null;
}
