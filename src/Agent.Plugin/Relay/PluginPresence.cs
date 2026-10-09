using System.Threading.Channels;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>
/// Which people have a stream open to them, so a proposal is announced to a phone only when its person
/// has walked away from every surface that would have shown it.
/// </summary>
/// <remarks>
/// A turn's stream and the event stream are both surfaces: each shows a proposal inline. A dwell timer
/// here would be a second, worse notion of the same fact, firing on somebody sitting in front of the chat.
/// </remarks>
internal sealed class PluginPresence(TimeProvider clock)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, (int Open, DateTimeOffset LastClosed)> _people = new(StringComparer.Ordinal);

    /// <summary>Marks <paramref name="subject"/> present until the returned scope is disposed.</summary>
    public IDisposable Enter(string subject)
    {
        lock (_gate)
        {
            var (open, last) = _people.GetValueOrDefault(subject);
            _people[subject] = (open + 1, last);
        }

        return new Scope(this, subject);
    }

    /// <summary>Whether <paramref name="subject"/> has a stream open, or had within <paramref name="grace"/>.</summary>
    public bool PresentWithin(string subject, TimeSpan grace)
    {
        lock (_gate)
        {
            if (!_people.TryGetValue(subject, out var state))
                return false;

            return state.Open > 0 || clock.GetUtcNow() - state.LastClosed < grace;
        }
    }

    private void Leave(string subject)
    {
        lock (_gate)
        {
            var (open, _) = _people.GetValueOrDefault(subject);
            _people[subject] = (Math.Max(0, open - 1), clock.GetUtcNow());
        }
    }

    private sealed class Scope(PluginPresence presence, string subject) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                presence.Leave(subject);
        }
    }
}

/// <summary>
/// The events the plugin itself adds to a person's stream: the ones only it knows, such as a proposal
/// that has started to run. Each goes to whoever is following the person's stream at that moment;
/// nothing is kept for a stream that is not connected.
/// </summary>
internal sealed class PluginEventHub
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, List<Channel<BrowserFrame>>> _followers = new(StringComparer.Ordinal);

    /// <summary>Sends <paramref name="frame"/> to every stream following <paramref name="subject"/>.</summary>
    public void Publish(string subject, BrowserFrame frame)
    {
        Channel<BrowserFrame>[] followers;
        lock (_gate)
            followers = _followers.TryGetValue(subject, out var list) ? [.. list] : [];

        foreach (var follower in followers)
            follower.Writer.TryWrite(frame);
    }

    /// <summary>Follows <paramref name="subject"/>; dispose the follower to stop.</summary>
    public Follower Follow(string subject)
    {
        var channel = Channel.CreateUnbounded<BrowserFrame>();
        lock (_gate)
        {
            if (!_followers.TryGetValue(subject, out var list))
                _followers[subject] = list = [];
            list.Add(channel);
        }

        return new Follower(this, subject, channel);
    }

    private void Unfollow(string subject, Channel<BrowserFrame> channel)
    {
        lock (_gate)
        {
            if (_followers.TryGetValue(subject, out var list) && list.Remove(channel) && list.Count == 0)
                _followers.Remove(subject);
        }

        channel.Writer.TryComplete();
    }

    /// <summary>One stream's view of the hub.</summary>
    public sealed class Follower(PluginEventHub hub, string subject, Channel<BrowserFrame> channel) : IDisposable
    {
        public ChannelReader<BrowserFrame> Frames => channel.Reader;

        public void Dispose() => hub.Unfollow(subject, channel);
    }
}
