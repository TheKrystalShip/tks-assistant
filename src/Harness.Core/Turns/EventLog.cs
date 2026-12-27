namespace TheKrystalShip.Harness.Turns;

/// <summary>What reading a log from a position found.</summary>
/// <param name="Events">Everything held after the position, in order.</param>
/// <param name="At">The position after them, to read on from.</param>
/// <param name="Lost">Whether something after the position is held no more.</param>
/// <param name="Ended">Whether the log has ended: with <paramref name="Events"/> read, nothing more will come.</param>
/// <param name="Changed">Completes when the log grows or ends after this read.</param>
internal readonly record struct LogRead<T>(IReadOnlyList<T> Events, long At, bool Lost, bool Ended, Task Changed);

/// <summary>
/// What happened, in order and up to a bound: a turn's, or a person's. Every reader follows it from a position of its own, so one that
/// comes late or reads slowly holds nothing up and misses nothing that is held.
/// </summary>
/// <param name="capacity">The most it holds; the oldest go past it.</param>
internal sealed class EventLog<T>(int capacity) where T : class
{
    private readonly Lock _gate = new();
    private readonly List<T> _events = [];
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _last;
    private bool _ended;
    private int _readers;
    private int _surfaces;

    /// <summary>The position of what was added last; 0 when nothing was.</summary>
    public long Last
    {
        get { lock (_gate) return _last; }
    }

    /// <summary>Everything held.</summary>
    public IReadOnlyList<T> Held
    {
        get { lock (_gate) return [.. _events]; }
    }

    /// <summary>How many read it.</summary>
    public int Readers
    {
        get { lock (_gate) return _readers; }
    }

    /// <summary>Whether a surface of the person reads it. A reader that only watches is not one.</summary>
    public bool Followed
    {
        get { lock (_gate) return _surfaces > 0; }
    }

    /// <summary>Adds what happened and wakes the readers; does nothing once the log has ended.</summary>
    public void Add(T happened)
    {
        lock (_gate)
        {
            if (_ended)
                return;
            _events.Add(happened);
            _last++;
            if (_events.Count > Math.Max(1, capacity))
                _events.RemoveRange(0, _events.Count - Math.Max(1, capacity));
            Wake();
        }
    }

    /// <summary>Nothing more is added, and the readers are woken to finish.</summary>
    public void End()
    {
        lock (_gate)
        {
            _ended = true;
            Wake();
        }
    }

    /// <summary>What was added after <paramref name="after"/>.</summary>
    public LogRead<T> Read(long after)
    {
        lock (_gate)
        {
            var before = _last - _events.Count;
            var start = (int)Math.Clamp(after - before, 0, _events.Count);
            return new LogRead<T>(_events.GetRange(start, _events.Count - start), _last, after < before, _ended, _changed.Task);
        }
    }

    /// <summary>Counts a reader until it is disposed, as a surface of the person's or as one that only watches.</summary>
    public IDisposable Attach(bool surface = true)
    {
        lock (_gate)
        {
            _readers++;
            if (surface)
                _surfaces++;
        }

        return new Reader(this, surface);
    }

    private void Wake() =>
        Interlocked.Exchange(ref _changed, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();

    private sealed class Reader(EventLog<T> log, bool surface) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            lock (log._gate)
            {
                log._readers--;
                if (surface)
                    log._surfaces--;
            }
        }
    }
}
