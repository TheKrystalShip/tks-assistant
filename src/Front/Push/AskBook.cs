using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Assistant.Front.Push;

/// <summary>An ask of one of a person's turns, from the moment the harness put it to them.</summary>
internal sealed class AskEntry
{
    public required string Agent { get; init; }

    public required string Subject { get; init; }

    public required string TurnId { get; init; }

    public required string ConversationId { get; init; }

    public required PermissionRequest Request { get; init; }

    public required DateTimeOffset SeenAt { get; init; }

    /// <summary>When a notification of the ask may go out: the end of the person's quiet hours; null when it may go now.</summary>
    public DateTimeOffset? NotifyAfter { get; init; }

    // The fields below change under the book's lock.

    /// <summary>Whether a notification went out for it.</summary>
    public bool Announced { get; set; }

    /// <summary>One of <see cref="PermissionReplies"/> once answered, or once its turn ended.</summary>
    public string? Reply { get; set; }

    /// <summary>Whether the answer came from a notification's button.</summary>
    public bool FromNotification { get; set; }

    /// <summary>Whether its turn ended before anybody answered it.</summary>
    public bool Lapsed { get; set; }

    /// <summary>Whether the ask has ended, answered or lapsed: its notification is rewritten once.</summary>
    public bool Settled { get; set; }
}

/// <summary>
/// The asks of the people the front follows: what is waiting on a person, and what the push worker tells one who walked away.
/// The follower of the person's event stream feeds it the <c>permission.asked</c> and <c>permission.replied</c> frames it reads.
/// </summary>
internal sealed class AskBook(TimeProvider clock)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, AskEntry> _asks = new(StringComparer.Ordinal);

    /// <summary>The harness put <paramref name="request"/> to the person.</summary>
    public void Asked(
        string agent, string subject, string turnId, string conversationId, PermissionRequest request, DateTimeOffset? notifyAfter = null)
    {
        lock (_gate)
        {
            _asks.TryAdd(request.RequestId, new AskEntry
            {
                Agent = agent,
                Subject = subject,
                TurnId = turnId,
                ConversationId = conversationId,
                Request = request,
                SeenAt = clock.GetUtcNow(),
                NotifyAfter = notifyAfter,
            });
        }
    }

    /// <summary>An ask was answered, wherever: the entry is settled and returned when it was still open.</summary>
    public AskEntry? Replied(string requestId, string reply)
    {
        lock (_gate)
        {
            if (!_asks.TryGetValue(requestId, out var entry) || entry.Settled)
                return null;
            entry.Reply ??= reply;
            entry.Settled = true;
            return entry;
        }
    }

    /// <summary>
    /// The person is answering <paramref name="requestId"/>, before the answer is relayed. False when the front knows no such
    /// ask of theirs, or it was answered.
    /// </summary>
    public bool Answering(string requestId, string subject, bool fromNotification)
    {
        lock (_gate)
        {
            if (!_asks.TryGetValue(requestId, out var entry) || entry.Reply is not null
                || !string.Equals(entry.Subject, subject, StringComparison.Ordinal))
                return false;
            entry.FromNotification = fromNotification;
            return true;
        }
    }

    /// <summary>The harness took an answer: the entry is closed at once, so a second answer is refused whether or not the frame has been read.</summary>
    public void Answered(string requestId, string reply)
    {
        lock (_gate)
        {
            if (_asks.TryGetValue(requestId, out var entry))
                entry.Reply ??= reply;
        }
    }

    /// <summary>The ask under <paramref name="requestId"/>; null when the front knows none.</summary>
    public AskEntry? Find(string requestId)
    {
        lock (_gate)
            return _asks.GetValueOrDefault(requestId);
    }

    /// <summary>
    /// The turn ended: its asks are forgotten, and those still waiting are returned lapsed, for their notifications to be
    /// rewritten.
    /// </summary>
    public IReadOnlyList<AskEntry> Ended(string turnId)
    {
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

    /// <summary>Asks still waiting that no notification went out for and that have waited at least <paramref name="age"/>.</summary>
    public IReadOnlyList<AskEntry> Unannounced(TimeSpan age)
    {
        var cutoff = clock.GetUtcNow() - age;
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            return [.. _asks.Values.Where(a => a.Reply is null && !a.Announced && a.SeenAt <= cutoff && (a.NotifyAfter is not { } after || after <= now))];
        }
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
