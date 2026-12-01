using Microsoft.Extensions.Time.Testing;

namespace TheKrystalShip.Agent.Mcp.Testing;

/// <summary>
/// The server's fake clock, which also says which timers are armed: a test that moves the clock to fire a timer waits until the
/// server has armed it, so the move lands on the timer and never past it.
/// </summary>
internal sealed class ObservedClock(DateTimeOffset start) : FakeTimeProvider(start)
{
    private readonly Lock _gate = new();
    private readonly List<TimeSpan> _live = [];
    private readonly List<(TimeSpan Due, TaskCompletionSource Armed)> _waiting = [];

    /// <summary>Completes once a timer that fires after <paramref name="due"/> is armed and not yet disposed.</summary>
    public Task ArmedAsync(TimeSpan due)
    {
        lock (_gate)
        {
            if (_live.Contains(due))
                return Task.CompletedTask;
            var armed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiting.Add((due, armed));
            return armed.Task;
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = base.CreateTimer(callback, state, dueTime, period);
        lock (_gate)
        {
            _live.Add(dueTime);
            foreach (var waiter in _waiting.Where(w => w.Due == dueTime).ToList())
            {
                _waiting.Remove(waiter);
                waiter.Armed.TrySetResult();
            }
        }

        return new Observed(timer, () =>
        {
            lock (_gate)
                _live.Remove(dueTime);
        });
    }

    private sealed class Observed(ITimer inner, Action disposed) : ITimer
    {
        private int _disposed;

        public bool Change(TimeSpan dueTime, TimeSpan period) => inner.Change(dueTime, period);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                disposed();
            inner.Dispose();
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
