using System.Collections.Concurrent;
using System.Threading.Channels;

namespace TheKrystalShip.Agent.Service.Turns;

/// <summary>A live subscription. Disposing it detaches the stream from the bus.</summary>
public sealed class ConversationEventSubscription : IDisposable
{
    private readonly Subscriber _subscriber;
    private readonly Action _release;

    internal ConversationEventSubscription(
        string streamId, ChannelReader<ConversationEvent> reader, Subscriber subscriber, Action release)
    {
        StreamId = streamId;
        Reader = reader;
        _subscriber = subscriber;
        _release = release;
    }

    public string StreamId { get; }

    public ChannelReader<ConversationEvent> Reader { get; }

    /// <summary>The conversation this stream is looking at, by the client's chat id, or null for none.</summary>
    public string? Attached => _subscriber.Attached;

    /// <summary>Whether frames were dropped for this stream and it owes itself a redraw.</summary>
    public bool NeedsRedraw => _subscriber.NeedsRedraw;

    /// <summary>Drop the backlog and clear the flag, once the redraw has been written.</summary>
    public void Redrawn() => _subscriber.Redrawn();

    public void Dispose() => _release();
}

/// <summary>
/// One open stream. <see cref="Attached"/> is the conversation it is looking at: turn frames are high-rate
/// and belong only to the surfaces rendering them, where the state events belong to every stream because
/// they are about the chat list rather than about one conversation.
/// </summary>
internal sealed class Subscriber(string ownerKey, Channel<ConversationEvent> channel)
{
    public string OwnerKey { get; } = ownerKey;
    public Channel<ConversationEvent> Channel { get; } = channel;
    public volatile string? Attached;

    /// <summary>Set when a frame could not be queued. A turn frame missed is a hole in a reply, so the
    /// writer answers it with a fresh attach rather than carrying on.</summary>
    public bool NeedsRedraw { get; private set; }

    public void Offer(ConversationEvent ev)
    {
        if (Channel.Writer.TryWrite(ev))
            return;
        // The state events state where something now stands rather than how it moved, so losing one is
        // survivable; a turn frame is a delta and losing one is not. Either way the answer is the same:
        // stop trusting the backlog and redraw.
        NeedsRedraw = true;
    }

    public void Redrawn()
    {
        while (Channel.Reader.TryRead(out _)) { }
        NeedsRedraw = false;
    }
}

/// <summary>
/// Fan-out of conversation changes to one person's own open streams, so two surfaces looking at one
/// conversation agree without either polling the other.
/// </summary>
/// <remarks>
/// <b>An optimisation, never a source of truth.</b> The bus is in memory and per person: nothing is
/// buffered for a stream that is not connected, and there is no replay or cursor — a reconnecting client
/// re-reads the listing, which restates everything.
/// </remarks>
public interface IConversationEventBus
{
    /// <summary>
    /// Deliver <paramref name="ev"/> to every live stream belonging to <paramref name="ownerKey"/>, and to
    /// no one else's. Never blocks and never throws: a change is not held up by whether anyone listens.
    /// </summary>
    void Publish(string ownerKey, ConversationEvent ev);

    /// <summary>
    /// Deliver to that person's streams looking at <paramref name="chatId"/>, and to no others. This is the
    /// turn-frame path: those frames arrive at token rate and mean nothing to a surface rendering a
    /// different conversation.
    /// </summary>
    void PublishToAttached(string ownerKey, string chatId, ConversationEvent ev);

    /// <summary>
    /// Deliver to exactly one of that person's streams — the answer to an attach, so a surface learns what
    /// it attached to through the same channel everything else arrives on.
    /// </summary>
    bool PublishTo(string streamId, string ownerKey, ConversationEvent ev);

    /// <summary>Open a new stream for <paramref name="ownerKey"/>. Dispose to close it.</summary>
    ConversationEventSubscription Subscribe(string ownerKey);

    /// <summary>Point a stream at a conversation, so it starts receiving that conversation's turn frames.</summary>
    bool Attach(string streamId, string ownerKey, string? chatId);

    /// <summary>
    /// Whether this person is around: a stream open now, or one that closed within
    /// <paramref name="grace"/>. It decides whether a turn nobody is attached to keeps running — a phone
    /// locking its screen must not kill the reply a desktop is watching.
    /// </summary>
    bool PresentWithin(string ownerKey, TimeSpan grace);
}

/// <inheritdoc/>
internal sealed class ConversationEventBus(TimeProvider clock) : IConversationEventBus
{
    /// <summary>
    /// Per-stream backlog. Deep enough that no realistic burst reaches it, and bounded because a stream
    /// nobody is draining must cost a fixed amount rather than grow.
    /// </summary>
    private const int Backlog = 64;

    // One flat map, keyed by stream. Publishing walks it and filters by owner: a nested per-owner map would
    // need its own emptiness race handled, and at the scale one assistant serves walking is cheaper than a
    // second data structure.
    private readonly ConcurrentDictionary<string, Subscriber> _streams = new(StringComparer.Ordinal);

    // When each person's last stream closed, so a turn survives the gap between a surface going away and
    // the same person's next one arriving.
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastSeen = new(StringComparer.Ordinal);

    public void Publish(string ownerKey, ConversationEvent ev)
    {
        foreach (var (_, subscriber) in _streams)
        {
            if (string.Equals(subscriber.OwnerKey, ownerKey, StringComparison.Ordinal))
                subscriber.Offer(ev);
        }
    }

    public void PublishToAttached(string ownerKey, string chatId, ConversationEvent ev)
    {
        foreach (var (_, subscriber) in _streams)
        {
            if (string.Equals(subscriber.OwnerKey, ownerKey, StringComparison.Ordinal)
                && string.Equals(subscriber.Attached, chatId, StringComparison.Ordinal))
                subscriber.Offer(ev);
        }
    }

    public bool PublishTo(string streamId, string ownerKey, ConversationEvent ev)
    {
        if (!_streams.TryGetValue(streamId, out var subscriber)
            || !string.Equals(subscriber.OwnerKey, ownerKey, StringComparison.Ordinal))
            return false;
        subscriber.Offer(ev);
        return true;
    }

    public ConversationEventSubscription Subscribe(string ownerKey)
    {
        // A turn frame per token, so the backlog is deep enough that only a stalled reader reaches it.
        // DropWrite rather than DropOldest: losing the oldest delta silently is how a reply arrives with a
        // hole in the middle, where a refused write is something the writer can answer with a redraw.
        var channel = Channel.CreateBounded<ConversationEvent>(new BoundedChannelOptions(Backlog)
        {
            FullMode = BoundedChannelFullMode.DropWrite,
            SingleReader = true,
        });

        var streamId = Guid.NewGuid().ToString("N");
        var subscriber = new Subscriber(ownerKey, channel);
        _streams[streamId] = subscriber;

        return new ConversationEventSubscription(streamId, channel.Reader, subscriber, () =>
        {
            _streams.TryRemove(streamId, out _);
            _lastSeen[ownerKey] = clock.GetUtcNow();
            channel.Writer.TryComplete();
        });
    }

    public bool Attach(string streamId, string ownerKey, string? chatId)
    {
        // Scoped to the caller: a stream id is not a handle on somebody else's stream.
        if (!_streams.TryGetValue(streamId, out var subscriber)
            || !string.Equals(subscriber.OwnerKey, ownerKey, StringComparison.Ordinal))
            return false;
        subscriber.Attached = chatId;
        return true;
    }

    public bool PresentWithin(string ownerKey, TimeSpan grace)
    {
        foreach (var (_, subscriber) in _streams)
        {
            if (string.Equals(subscriber.OwnerKey, ownerKey, StringComparison.Ordinal))
                return true;
        }
        return _lastSeen.TryGetValue(ownerKey, out var last)
            && clock.GetUtcNow() - last <= grace;
    }
}
