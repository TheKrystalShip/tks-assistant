namespace TheKrystalShip.Harness;

/// <summary>
/// A clock that reads one instant as now (<see cref="HarnessOptions.FixedTime"/>). Its timers and timestamps are the
/// system's, so a wait or a timeout still ends, and its local zone is the host's.
/// </summary>
public sealed class FixedClock(DateTimeOffset now) : TimeProvider
{
    private readonly DateTimeOffset _now = now.ToUniversalTime();

    /// <summary>The clock for <paramref name="fixedTime"/>: a fixed one, or the system's when it is unset.</summary>
    public static TimeProvider For(DateTimeOffset? fixedTime) =>
        fixedTime is { } at ? new FixedClock(at) : System;

    public override DateTimeOffset GetUtcNow() => _now;
}
