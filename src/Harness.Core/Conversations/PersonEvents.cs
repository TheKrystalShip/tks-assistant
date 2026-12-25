using System.Text.Json;

using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Turns;

namespace TheKrystalShip.Harness.Conversations;

/// <summary>
/// The conversation-level events of every person, each person's a numbered log that any number of their
/// surfaces follow from a position (<c>GET /people/{subject}/events</c>).
/// </summary>
/// <remarks>
/// <para>
/// A person's surfaces share conversations, and a change made through one is news to the rest: a
/// conversation started, a turn recorded, a switch flipped, a change made or settled, an ask waiting or answered. The events
/// carry no content beyond what a reader needs to decide what to re-read.
/// </para>
/// <para>
/// A log is scoped to a plugin and a subject, so a plugin follows only its own people. It is held in
/// memory and bounded, and its numbers go on from the time it was begun, in milliseconds: a position from the log of a
/// harness that has restarted is older than every number of the new one. A reader whose position is older than the log, or
/// newer than it, is told with a <c>log.gap</c> frame and replayed what is held.
/// </para>
/// </remarks>
internal sealed class PersonEvents(IOptions<HarnessOptions> options, TimeProvider clock)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<(string Plugin, string Subject), PersonLog> _logs = [];

    /// <summary>Adds <paramref name="frame"/> to the person's log and wakes whoever follows it.</summary>
    public void Publish(string plugin, string subject, HarnessFrame frame)
    {
        Open(plugin, subject).Publish(frame);
        Prune();
    }

    /// <summary>
    /// Whether a surface of the person reads their log now. A reader that only watches (<c>watch=1</c> on the stream: the
    /// front, which keeps one open for every person to learn what they would be told of) is no surface.
    /// </summary>
    public bool Followed(string plugin, string subject)
    {
        lock (_gate)
            return _logs.TryGetValue((plugin, subject), out var log) && log.Followed;
    }

    /// <summary>The person's log, made on first use.</summary>
    public IFrameLog Follow(string plugin, string subject) => Open(plugin, subject);

    private PersonLog Open(string plugin, string subject)
    {
        lock (_gate)
        {
            if (!_logs.TryGetValue((plugin, subject), out var log))
                _logs[(plugin, subject)] = log = new PersonLog(Math.Max(1, options.Value.MaxPersonEvents), clock);
            return log;
        }
    }

    // A log nobody follows and nothing has been added to for the retention window is dropped, so the map
    // holds the people who are active.
    private void Prune()
    {
        var cutoff = clock.GetUtcNow() - options.Value.LogRetention;
        lock (_gate)
        {
            foreach (var key in _logs.Where(l => l.Value.IsIdle(cutoff)).Select(l => l.Key).ToList())
                _logs.Remove(key);
        }
    }

    /// <summary>One person's log.</summary>
    private sealed class PersonLog(int capacity, TimeProvider clock) : IFrameLog
    {
        private readonly long _begun = clock.GetUtcNow().ToUnixTimeMilliseconds();
        private readonly Lock _gate = new();
        private readonly List<LoggedFrame> _frames = [];

        private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long _count;
        private int _readers;
        private int _surfaces;
        private DateTimeOffset _touched = clock.GetUtcNow();

        public long LastSeq
        {
            get { lock (_gate) return _count == 0 ? 0 : Next - 1; }
        }

        // The number the next event takes.
        private long Next => _begun + _count;

        public void Publish(HarnessFrame frame)
        {
            lock (_gate)
            {
                frame.Seq = Next;
                _count++;
                var json = JsonSerializer.Serialize(frame, frame.GetType(), AgentContractsJsonContext.Default);
                _frames.Add(new LoggedFrame(frame.Seq, frame.Type, json));
                while (_frames.Count > capacity)
                    _frames.RemoveAt(0);

                _touched = clock.GetUtcNow();
                var woken = _changed;
                _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                woken.TrySetResult();
            }
        }

        public LogRead Read(long after)
        {
            lock (_gate)
            {
                var first = _frames.Count > 0 ? _frames[0].Seq : Next;

                // A reader with no position begins where the log did.
                if (after <= 0)
                    after = _begun - 1;

                // A position past the newest frame is from a log that no longer exists: start over, and say so.
                var stale = after >= Next;
                if (stale)
                    after = first - 1;
                long? gap = stale || after + 1 < first ? first : null;
                var start = (int)Math.Clamp(after + 1 - first, 0, _frames.Count);
                return new LogRead(_frames.GetRange(start, _frames.Count - start), gap, false, _changed.Task);
            }
        }

        public bool Followed
        {
            get { lock (_gate) return _surfaces > 0; }
        }

        public IDisposable Attach(bool surface = true)
        {
            lock (_gate)
            {
                _readers++;
                if (surface)
                    _surfaces++;
                _touched = clock.GetUtcNow();
            }

            return new Reader(this, surface);
        }

        public bool IsIdle(DateTimeOffset cutoff)
        {
            lock (_gate)
                return _readers == 0 && _touched < cutoff;
        }

        private void Detach(bool surface)
        {
            lock (_gate)
            {
                _readers--;
                if (surface)
                    _surfaces--;
                _touched = clock.GetUtcNow();
            }
        }

        private sealed class Reader(PersonLog log, bool surface) : IDisposable
        {
            private int _disposed;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                    log.Detach(surface);
            }
        }
    }
}
