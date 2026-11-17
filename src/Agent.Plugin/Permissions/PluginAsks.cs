using System.Collections.Concurrent;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>An ask of one of the plugin's turns, from the moment the harness put it to the person.</summary>
internal sealed class AskEntry
{
    public required PluginPerson Owner { get; init; }

    public required string TurnId { get; init; }

    public required string ConversationId { get; init; }

    public required PermissionRequest Request { get; init; }

    // The fields below change under the book's lock.

    /// <summary>Whether a notification went out for it.</summary>
    public bool Announced { get; set; }

    /// <summary>One of <see cref="PermissionReplies"/> once answered, or once its turn ended.</summary>
    public string? Reply { get; set; }

    /// <summary>The person who answered, as the plugin resolved them from the session their answer carried.</summary>
    public PluginPerson? Answerer { get; set; }

    /// <summary>Whether the answer came from a notification's button.</summary>
    public bool FromNotification { get; set; }

    /// <summary>Whether its turn ended before anybody answered it.</summary>
    public bool Lapsed { get; set; }

    /// <summary>Whether the turn's <c>permission.replied</c> was read, or the turn ended: its notification is rewritten once.</summary>
    public bool Settled { get; set; }
}

/// <summary>
/// The asks of the plugin's turns: what a running tool waits on, and what the push worker tells a person who
/// walked away. The turn's pump feeds it the <c>permission.asked</c> and <c>permission.replied</c> frames it
/// reads, and a tool waits here for the reply to its own call.
/// </summary>
internal sealed class PluginAsks
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, AskEntry> _asks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string TurnId, string CallId), TaskCompletionSource<PermissionRepliedFrame>> _waiting = new();

    /// <summary>
    /// The reply a call of <paramref name="turnId"/> will get, registered before the call asks so a reply that
    /// arrives first is not lost. Dispose of the registration with <see cref="StopWaiting"/>.
    /// </summary>
    public Task<PermissionRepliedFrame> WaitFor(string turnId, string callId) =>
        _waiting.GetOrAdd((turnId, callId), _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

    public void StopWaiting(string turnId, string callId) => _waiting.TryRemove((turnId, callId), out _);

    /// <summary>The harness put <paramref name="request"/> to the person.</summary>
    public void Asked(PluginPerson owner, string turnId, string conversationId, PermissionRequest request)
    {
        lock (_gate)
            _asks.TryAdd(request.RequestId, new AskEntry { Owner = owner, TurnId = turnId, ConversationId = conversationId, Request = request });
    }

    /// <summary>
    /// An ask was answered: the waiting call goes on, and the entry is settled. Returns the entry when it was
    /// waiting, for its notification to be rewritten.
    /// </summary>
    public AskEntry? Replied(string turnId, PermissionRepliedFrame replied)
    {
        if (_waiting.TryGetValue((turnId, replied.CallId), out var waiter))
            waiter.TrySetResult(replied);

        lock (_gate)
        {
            if (!_asks.TryGetValue(replied.RequestId, out var entry) || entry.Settled)
                return null;
            entry.Reply = replied.Reply;
            entry.Settled = true;
            return entry;
        }
    }

    /// <summary>
    /// The person answering <paramref name="requestId"/>, before the answer is relayed, so the call goes on as
    /// them. False when the plugin knows no such ask of <paramref name="answerer"/>'s, or it was answered.
    /// </summary>
    public bool Answering(string requestId, PluginPerson answerer, bool fromNotification)
    {
        lock (_gate)
        {
            if (!_asks.TryGetValue(requestId, out var entry) || entry.Reply is not null
                || !string.Equals(entry.Owner.Subject, answerer.Subject, StringComparison.Ordinal))
                return false;
            entry.Answerer = answerer;
            entry.FromNotification = fromNotification;
            return true;
        }
    }

    /// <summary>
    /// The harness took an answer to <paramref name="requestId"/>: the entry is settled at once, so a second answer
    /// is refused here whether or not the turn's <c>permission.replied</c> has been read yet.
    /// </summary>
    public void Answered(string requestId, string reply)
    {
        lock (_gate)
        {
            if (_asks.TryGetValue(requestId, out var entry))
                entry.Reply ??= reply;
        }
    }

    /// <summary>The ask under <paramref name="requestId"/>; null when the plugin knows none.</summary>
    public AskEntry? Find(string requestId)
    {
        lock (_gate)
            return _asks.GetValueOrDefault(requestId);
    }

    /// <summary>Who the call that asked <paramref name="requestId"/> goes on as: the answerer, or null for the turn's person.</summary>
    public PluginPerson? AnswererOf(string requestId)
    {
        lock (_gate)
            return _asks.TryGetValue(requestId, out var entry) ? entry.Answerer : null;
    }

    /// <summary>
    /// The turn <paramref name="turnId"/> ended: its asks are forgotten, and those still waiting are returned
    /// lapsed, for their notifications to be rewritten.
    /// </summary>
    public IReadOnlyList<AskEntry> Ended(string turnId)
    {
        foreach (var key in _waiting.Keys.Where(k => k.TurnId == turnId).ToList())
            if (_waiting.TryRemove(key, out var waiter))
                waiter.TrySetCanceled();

        lock (_gate)
        {
            var ended = _asks.Values.Where(a => a.TurnId == turnId).ToList();
            foreach (var entry in ended)
            {
                _asks.Remove(entry.Request.RequestId);
                if (entry.Reply is null)
                {
                    entry.Reply = PermissionReplies.Reject;
                    entry.Lapsed = true;
                }

                entry.Settled = true;
            }

            return [.. ended.Where(e => e.Lapsed)];
        }
    }

    /// <summary>Asks still waiting that no notification went out for.</summary>
    public IReadOnlyList<AskEntry> Unannounced()
    {
        lock (_gate)
            return [.. _asks.Values.Where(a => a.Reply is null && !a.Announced)];
    }

    public void MarkAnnounced(string requestId)
    {
        lock (_gate)
        {
            if (_asks.TryGetValue(requestId, out var entry))
                entry.Announced = true;
        }
    }
}
