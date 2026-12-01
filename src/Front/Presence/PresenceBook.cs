using System.Threading.Channels;

namespace TheKrystalShip.Assistant.Front.Presence;

/// <summary>
/// Which people have a stream of the front's open to them, per agent, so an ask or a finished turn is announced to a phone
/// only when its person has walked away from every surface that would have shown it.
/// </summary>
/// <remarks>
/// A turn's stream and the event stream are both surfaces: each shows an ask inline. The front's own follower of a person's
/// event stream at the harness is not one, since nobody reads it.
/// </remarks>
internal sealed class PresenceBook(TimeProvider clock)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<(string Agent, string Subject), (int Open, DateTimeOffset LastClosed)> _people = [];

    /// <summary>Marks the person present until the returned scope is disposed.</summary>
    public IDisposable Enter(string agent, string subject)
    {
        lock (_gate)
        {
            var (open, last) = _people.GetValueOrDefault((agent, subject));
            _people[(agent, subject)] = (open + 1, last);
        }

        return new Scope(this, agent, subject);
    }

    /// <summary>Whether the person has a stream open, or had within <paramref name="grace"/>.</summary>
    public bool PresentWithin(string agent, string subject, TimeSpan grace)
    {
        lock (_gate)
        {
            if (!_people.TryGetValue((agent, subject), out var state))
                return false;

            return state.Open > 0 || clock.GetUtcNow() - state.LastClosed < grace;
        }
    }

    private void Leave(string agent, string subject)
    {
        lock (_gate)
        {
            var (open, _) = _people.GetValueOrDefault((agent, subject));
            _people[(agent, subject)] = (Math.Max(0, open - 1), clock.GetUtcNow());
        }
    }

    private sealed class Scope(PresenceBook book, string agent, string subject) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                book.Leave(agent, subject);
        }
    }
}

/// <summary>
/// The events the front itself adds to a person's stream: the ones only it knows, such as a change whose undo has started to
/// run. Each goes to whoever follows the person's stream at that moment; nothing is kept for a stream that is not connected.
/// </summary>
internal sealed class FrontEventHub
{
    private readonly Lock _gate = new();
    private readonly Dictionary<(string Agent, string Subject), List<Channel<string>>> _followers = [];

    /// <summary>Sends an SSE block to every stream following the person.</summary>
    public void Publish(string agent, string subject, string block)
    {
        Channel<string>[] followers;
        lock (_gate)
            followers = _followers.TryGetValue((agent, subject), out var list) ? [.. list] : [];

        foreach (var follower in followers)
            follower.Writer.TryWrite(block);
    }

    /// <summary>Follows the person; dispose the follower to stop.</summary>
    public Follower Follow(string agent, string subject)
    {
        var channel = Channel.CreateUnbounded<string>();
        lock (_gate)
        {
            if (!_followers.TryGetValue((agent, subject), out var list))
                _followers[(agent, subject)] = list = [];
            list.Add(channel);
        }

        return new Follower(this, agent, subject, channel);
    }

    private void Unfollow(string agent, string subject, Channel<string> channel)
    {
        lock (_gate)
        {
            if (_followers.TryGetValue((agent, subject), out var list) && list.Remove(channel) && list.Count == 0)
                _followers.Remove((agent, subject));
        }

        channel.Writer.TryComplete();
    }

    public sealed class Follower(FrontEventHub hub, string agent, string subject, Channel<string> channel) : IDisposable
    {
        public ChannelReader<string> Blocks => channel.Reader;

        public void Dispose() => hub.Unfollow(agent, subject, channel);
    }
}
