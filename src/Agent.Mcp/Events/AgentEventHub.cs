using System.Globalization;
using System.Text.Json;

namespace TheKrystalShip.Agent.Mcp;

/// <summary>
/// Where a product publishes the occurrences of its event types. It holds the most recent of each type in memory, which
/// <c>events/poll</c> and <c>events/stream</c> read: a cursor names the hub's epoch and the last sequence a client has seen, so a
/// poll resumes exactly after it, and a cursor from before the server restarted, or from before the oldest event still held, is
/// answered from the start of what is held, <c>truncated</c>. An event is at most once across a restart.
/// </summary>
public sealed class AgentEventHub
{
    /// <summary>The most events held for each type.</summary>
    public const int Capacity = 1000;

    private readonly AgentMcpRuntime _runtime;
    private readonly string _epoch = Guid.NewGuid().ToString("N")[..8];
    private readonly Dictionary<string, Stream> _streams = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    internal AgentEventHub(AgentMcpRuntime runtime)
    {
        _runtime = runtime;
    }

    /// <summary>
    /// Publishes an occurrence of the event type <paramref name="name"/>. <paramref name="eventId"/> is the upstream's own id
    /// when it has one, so the same occurrence published twice is held once; absent, the hub numbers it.
    /// </summary>
    /// <returns>The occurrence's event id.</returns>
    public string Publish<TPayload>(string name, TPayload payload, string? eventId = null)
        where TPayload : class
    {
        var type = _runtime.Events.FirstOrDefault(e => string.Equals(e.Name, name, StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"The event type {name} is not declared.");
        if (type.Polled)
            throw new InvalidOperationException($"The event type {name} is read when a person polls; nothing is published to it.");

        if (type.PayloadType != typeof(TPayload))
            throw new InvalidOperationException($"The event type {name} carries {type.PayloadType.Name}, not {typeof(TPayload).Name}.");

        var data = type.Pack(payload);
        List<TaskCompletionSource> wake;
        lock (_gate)
        {
            var stream = Of(name);
            var id = eventId ?? $"{_epoch}-{name}-{stream.Next}";
            if (stream.Held.Any(e => e.Id == id))
                return id;

            stream.Held.Add(new Held(stream.Next++, id, _runtime.Time.GetUtcNow(), payload, data));
            if (stream.Held.Count > Capacity)
                stream.Held.RemoveAt(0);
            wake = [.. stream.Waiting];
            stream.Waiting.Clear();
            foreach (var waiter in wake)
                waiter.TrySetResult();
            return id;
        }
    }

    /// <summary>What a read found.</summary>
    internal sealed record Batch(IReadOnlyList<Held> Events, string Cursor, bool Truncated, bool HasMore);

    /// <summary>One held occurrence.</summary>
    internal sealed record Held(long Seq, string Id, DateTimeOffset At, object Payload, JsonElement Data);

    /// <summary>The cursor at the head of <paramref name="name"/>: everything published so far is behind it.</summary>
    internal string Head(string name)
    {
        lock (_gate)
            return Cursor(Of(name).Next - 1);
    }

    /// <summary>
    /// The occurrences after <paramref name="cursor"/> that <paramref name="keep"/> accepts, at most <paramref name="max"/>,
    /// and the cursor after them. A null cursor reads nothing and answers the head.
    /// </summary>
    internal Batch Read(string name, string? cursor, long? maxAgeMs, int max, Func<Held, bool> keep)
    {
        lock (_gate)
        {
            var stream = Of(name);
            var head = stream.Next - 1;
            if (cursor is null)
                return new Batch([], Cursor(head), false, false);

            var oldest = stream.Held.Count > 0 ? stream.Held[0].Seq : stream.Next;
            var truncated = false;
            long from;
            if (!TryParse(cursor, out var epoch, out var seq) || epoch != _epoch)
            {
                // The server restarted or the cursor is not one it gave: everything it holds is new to the client.
                from = oldest - 1;
                truncated = true;
            }
            else if (seq < oldest - 1)
            {
                from = oldest - 1;
                truncated = true;
            }
            else
            {
                from = Math.Min(seq, head);
            }

            var floor = maxAgeMs is { } age ? _runtime.Time.GetUtcNow() - TimeSpan.FromMilliseconds(age) : (DateTimeOffset?)null;
            var found = new List<Held>();
            var last = from;
            var hasMore = false;
            foreach (var held in stream.Held.Where(h => h.Seq > from))
            {
                if (found.Count >= max)
                {
                    hasMore = true;
                    break;
                }

                last = held.Seq;
                if (floor is { } cutoff && held.At < cutoff)
                {
                    truncated = true;
                    continue;
                }

                if (keep(held))
                    found.Add(held);
            }

            return new Batch(found, Cursor(hasMore ? last : head), truncated, hasMore);
        }
    }

    /// <summary>The cursor of <paramref name="held"/>: the position just after it.</summary>
    internal string CursorOf(Held held) => Cursor(held.Seq);

    /// <summary>Completes when an occurrence of <paramref name="name"/> newer than <paramref name="cursor"/> is held.</summary>
    internal Task NextAsync(string name, string? cursor, CancellationToken cancellationToken)
    {
        TaskCompletionSource waiter;
        lock (_gate)
        {
            var stream = Of(name);
            var after = cursor is not null && TryParse(cursor, out var epoch, out var seq) && epoch == _epoch ? seq : stream.Next - 1;
            if (stream.Next - 1 > after)
                return Task.CompletedTask;
            waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            stream.Waiting.Add(waiter);
        }

        return waiter.Task.WaitAsync(cancellationToken);
    }

    private Stream Of(string name)
    {
        if (!_streams.TryGetValue(name, out var stream))
            _streams[name] = stream = new Stream();
        return stream;
    }

    private string Cursor(long seq) => $"{_epoch}.{seq.ToString(CultureInfo.InvariantCulture)}";

    private static bool TryParse(string cursor, out string epoch, out long seq)
    {
        var dot = cursor.IndexOf('.', StringComparison.Ordinal);
        epoch = dot > 0 ? cursor[..dot] : "";
        seq = 0;
        return dot > 0 && long.TryParse(cursor[(dot + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out seq);
    }

    private sealed class Stream
    {
        public long Next = 1;
        public readonly List<Held> Held = [];
        public readonly List<TaskCompletionSource> Waiting = [];
    }
}
