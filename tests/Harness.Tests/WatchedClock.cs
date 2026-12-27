using Microsoft.Extensions.Time.Testing;

using TheKrystalShip.Testing;

namespace TheKrystalShip.Harness.Tests;

/// <summary>A clock a test moves, which says when something waits on it for a given time.</summary>
internal sealed class WatchedClock() : FakeTimeProvider(new DateTimeOffset(2026, 10, 9, 14, 3, 0, TimeSpan.Zero))
{
    private readonly Lock _gate = new();
    private readonly List<TimeSpan> _set = [];

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = base.CreateTimer(callback, state, dueTime, period);
        lock (_gate)
            _set.Add(dueTime);
        return timer;
    }

    /// <summary>Waits until something waits on the clock for <paramref name="due"/>, so moving the clock by it reaches that wait.</summary>
    public Task SetAsync(TimeSpan due) => Eventually.Holds(
        () =>
        {
            lock (_gate)
                return _set.Contains(due);
        },
        $"something waits for {due}");
}
